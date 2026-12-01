using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using QuickMail.Models;

namespace QuickMail.Services;

public partial class LocalStoreService
{
    private static string BuildAttachmentMetadataPredicate(QuickSearchTerm term, SqliteCommand command,
        string jsonValue, string parameter)
    {
        if (term.Field == QuickSearchField.Extension)
        {
            var extension = term.Value.Trim().TrimStart('.');
            if (extension.Length is < 1 or > 16 || extension.Any(c => !char.IsAsciiLetterOrDigit(c)))
                throw new FormatException($"Invalid file extension '{term.Value}'. Use X:PDF, for example.");
            command.Parameters.AddWithValue(parameter, "." + extension.ToLowerInvariant());
            return $"substr(lower(COALESCE(json_extract({jsonValue},'$.FileName'),'')),-length({parameter}))={parameter}";
        }

        var mb = QuickSearchParser.ParseSizeMb(term.Value);
        var bytes = mb * 1_048_576m;
        var size = $"CAST(COALESCE(json_extract({jsonValue},'$.FileSize'),0) AS REAL)";
        if (term.Operator == "=")
        {
            command.Parameters.AddWithValue(parameter, (double)Math.Max(0, bytes - 0.005m * 1_048_576m));
            command.Parameters.AddWithValue(parameter + "e", (double)(bytes + 0.005m * 1_048_576m));
            return $"({size}>={parameter} AND {size}<{parameter}e)";
        }
        command.Parameters.AddWithValue(parameter, (double)bytes);
        return $"{size}{term.Operator}{parameter}";
    }

    public async Task<List<AttachmentBrowserItem>> BrowseAttachmentsAsync(string search,
        IReadOnlyList<MailMessageSummary>? scope, CancellationToken ct = default)
    {
        using var timing = PerformanceLogService.Measure("Attachment explorer: metadata search",
            $"queryLength={search.Trim().Length}; scope={(scope == null ? "everywhere" : scope.Count.ToString())}");
        await using var connection = await OpenAsync();
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
        ct.ThrowIfCancellationRequested();
        if (scope != null)
        {
            await using var create = connection.CreateCommand();
            create.CommandText = "CREATE TEMP TABLE IF NOT EXISTS AttachmentScope(a TEXT,u TEXT,f TEXT,PRIMARY KEY(a,u,f)); DELETE FROM AttachmentScope;";
            await create.ExecuteNonQueryAsync(ct);
            using var transaction = connection.BeginTransaction();
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT OR IGNORE INTO AttachmentScope VALUES($a,$u,$f);";
            var a = insert.Parameters.Add("$a", Microsoft.Data.Sqlite.SqliteType.Text);
            var u = insert.Parameters.Add("$u", Microsoft.Data.Sqlite.SqliteType.Text);
            var f = insert.Parameters.Add("$f", Microsoft.Data.Sqlite.SqliteType.Text);
            foreach (var message in scope)
            {
                ct.ThrowIfCancellationRequested();
                a.Value = message.AccountId.ToString(); u.Value = message.MessageId; f.Value = message.FolderName;
                await insert.ExecuteNonQueryAsync(ct);
            }
            transaction.Commit();
        }
        await using var command = connection.CreateCommand();
        var parsed = QuickSearchParser.Parse(search);
        var filters = new List<string>();
        var parameterIndex = 0;
        foreach (var group in parsed.Groups)
        {
            var alternatives = new List<string>();
            foreach (var term in group.Alternatives)
            {
                var p = "$filter" + parameterIndex++;
                switch (term.Field)
                {
                    case QuickSearchField.Date:
                        var (start, end) = QuickSearchParser.ParseDateRange(term.Value);
                        if (term.Operator == "=")
                        {
                            command.Parameters.AddWithValue(p, start.UtcTicks);
                            command.Parameters.AddWithValue(p + "e", end.UtcTicks);
                            alternatives.Add($"(s.date_ticks>={p} AND s.date_ticks<{p}e)");
                        }
                        else
                        {
                            command.Parameters.AddWithValue(p, term.Operator is ">" or "<=" ? end.UtcTicks : start.UtcTicks);
                            var op = term.Operator switch { ">" => ">=", "<=" => "<", _ => term.Operator };
                            alternatives.Add($"s.date_ticks{op}{p}");
                        }
                        break;
                    case QuickSearchField.Extension or QuickSearchField.SizeMb:
                        alternatives.Add(BuildAttachmentMetadataPredicate(term, command, "j.value", p));
                        break;
                    case QuickSearchField.Any or QuickSearchField.AttachmentName or QuickSearchField.Subject or QuickSearchField.From:
                        command.Parameters.AddWithValue(p, term.Value);
                        var attachmentName = $"instr(lower(COALESCE(json_extract(j.value,'$.FileName'),'')),lower({p}))>0";
                        alternatives.Add(term.Field switch
                        {
                            QuickSearchField.AttachmentName => attachmentName,
                            QuickSearchField.Subject => $"instr(lower(s.subject),lower({p}))>0",
                            QuickSearchField.From => $"instr(lower(s.from_disp),lower({p}))>0",
                            _ => $"({attachmentName} OR instr(lower(s.subject),lower({p}))>0 OR instr(lower(s.from_disp),lower({p}))>0)"
                        });
                        break;
                    default:
                        throw new FormatException($"{term.Field} is not supported in Attachment Explorer. Use text, F, D, X or SMB.");
                }
            }
            filters.Add("(" + string.Join(" OR ", alternatives) + ")");
        }
        command.CommandText = """
            SELECT s.account_id,s.unique_id,s.folder_name,s.from_disp,s.subject,s.date_ticks,j.value
            FROM MessageDetail d JOIN MessageSummary s
              ON s.account_id=d.account_id AND s.unique_id=d.unique_id AND s.folder_name=d.folder_name
            JOIN json_each(CASE WHEN json_valid(d.attachments_json) THEN d.attachments_json ELSE '[]' END) j
            -- Cached detail writes maintain has_attachments, and summary refreshes preserve it.
            -- Use its existing index before reading large MessageDetail rows / expanding JSON.
            WHERE s.has_attachments=1 AND COALESCE(json_extract(j.value,'$.IsInline'),0)=0
            """ + (filters.Count == 0 ? "" : " AND " + string.Join(" AND ", filters)) +
            (scope == null ? "" : " AND EXISTS(SELECT 1 FROM AttachmentScope t WHERE t.a=s.account_id AND t.u=s.unique_id AND t.f=s.folder_name)") +
            " ORDER BY s.date_ticks DESC,s.account_id,s.unique_id,j.key LIMIT 10001;";
        var results = new List<AttachmentBrowserItem>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var attachment = JsonSerializer.Deserialize<AttachmentModel>(reader.GetString(6));
            if (attachment == null) continue;
            results.Add(new(new MailMessageSummary
            {
                AccountId = Guid.Parse(reader.GetString(0)), MessageId = reader.GetString(1),
                FolderName = reader.GetString(2), From = reader.GetString(3), Subject = reader.GetString(4),
                Date = new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero)
            }, attachment));
        }
        return results;
    }

    public async Task<string?> GetRecoveryHashAsync(string path, CancellationToken ct)
    {
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sha256 FROM AttachmentFileHashCache WHERE source_path=$p;";
        command.Parameters.AddWithValue("$p", path);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task RelinkAttachmentAsync(AttachmentBrowserItem item, string replacement, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(replacement) || !File.Exists(replacement))
            throw new IOException("The replacement file is no longer available.");
        await using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT attachments_json FROM MessageDetail WHERE account_id=$a AND unique_id=$u AND folder_name=$f;";
        command.Parameters.AddWithValue("$a", item.Message.AccountId.ToString());
        command.Parameters.AddWithValue("$u", item.Message.MessageId);
        command.Parameters.AddWithValue("$f", item.Message.FolderName);
        var json = await command.ExecuteScalarAsync(ct) as string;
        var attachments = json == null ? null : JsonSerializer.Deserialize<List<AttachmentMeta>>(json);
        var indexes = attachments?.Select((a,i) => (a,i)).Where(x => x.a.FileName == item.Name && x.a.PartSpecifier == item.SourcePath).ToList();
        if (attachments == null || indexes?.Count != 1)
            throw new InvalidOperationException("The message or attachment has changed. Refresh the list before repairing it.");
        var index = indexes[0].i;
        attachments[index] = attachments[index] with { PartSpecifier = replacement, FileSize = new FileInfo(replacement).Length };
        command.CommandText = "UPDATE MessageDetail SET attachments_json=$json WHERE account_id=$a AND unique_id=$u AND folder_name=$f;";
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(attachments));
        await command.ExecuteNonQueryAsync(ct);
        command.CommandText = "DELETE FROM AttachmentContentFts WHERE rowid IN (SELECT fts_rowid FROM AttachmentContent WHERE account_id=$a AND unique_id=$u AND folder_name=$f AND attachment_name=$n); DELETE FROM AttachmentContent WHERE account_id=$a AND unique_id=$u AND folder_name=$f AND attachment_name=$n;";
        command.Parameters.AddWithValue("$n", item.Name);
        await command.ExecuteNonQueryAsync(ct);
        transaction.Commit();
        await RecordMessageActivityAsync(item.Message, "Attachment repaired", item.Name, ct);
    }

    public string RecoveredAttachmentDirectory => Path.Combine(Path.GetDirectoryName(_dbPath)!, "Attachments", "Recovered");
}
