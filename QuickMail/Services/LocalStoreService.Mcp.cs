using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using QuickMail.Models;

namespace QuickMail.Services;

public sealed record McpAttachmentRow(Guid AccountId, string Folder, string MessageId,
    int AttachmentId, string Name, string MimeType, long Size, string? SourcePath,
    string? Sha256);

public partial class LocalStoreService
{
    /// <summary>Reads attachment metadata for a whole MCP page in one SQLite query.</summary>
    public async Task<IReadOnlyList<McpAttachmentRow>> LoadMcpAttachmentsAsync(
        IReadOnlyList<MailMessageSummary> messages, CancellationToken ct = default)
    {
        if (messages.Count == 0) return [];
        var rows = new List<McpAttachmentRow>();
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        var keys = new List<string>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            keys.Add($"($a{i},$u{i},$f{i})");
            command.Parameters.AddWithValue($"$a{i}", messages[i].AccountId.ToString());
            command.Parameters.AddWithValue($"$u{i}", messages[i].MessageId);
            command.Parameters.AddWithValue($"$f{i}", messages[i].FolderName);
        }
        command.CommandText = $"""
            WITH requested(a,u,f) AS (VALUES {string.Join(',', keys)})
            SELECT d.account_id,d.folder_name,d.unique_id,j.key,j.value,
                   h.sha256,h.file_length,h.last_write_utc_ticks
            FROM requested r JOIN MessageDetail d
              ON d.account_id=r.a AND d.unique_id=r.u AND d.folder_name=r.f
            JOIN json_each(CASE WHEN json_valid(d.attachments_json) THEN d.attachments_json ELSE '[]' END) j
            LEFT JOIN AttachmentFileHashCache h ON h.source_path=json_extract(j.value,'$.PartSpecifier')
            WHERE COALESCE(json_extract(j.value,'$.IsInline'),0)=0
            ORDER BY d.account_id,d.folder_name,d.unique_id,CAST(j.key AS INTEGER);
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var attachment = System.Text.Json.JsonSerializer.Deserialize<AttachmentModel>(reader.GetString(4));
            if (attachment == null) continue;
            var path = attachment.PartSpecifier;
            string? hash = null;
            if (!reader.IsDBNull(5) && !string.IsNullOrWhiteSpace(path) &&
                Path.IsPathFullyQualified(path) && File.Exists(path))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length == reader.GetInt64(6) && info.LastWriteTimeUtc.Ticks == reader.GetInt64(7))
                        hash = reader.GetString(5);
                }
                catch (IOException) { /* Stale/unavailable files have no trustworthy cached hash. */ }
                catch (UnauthorizedAccessException) { }
            }
            rows.Add(new McpAttachmentRow(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                reader.GetString(2), Convert.ToInt32(reader.GetValue(3)), attachment.FileName,
                attachment.ContentType, attachment.FileSize, path, hash));
        }
        await reader.DisposeAsync();
        // The attachment index may lag behind newly received mail. Populate the hash cache
        // on demand so every materialized attachment in this MCP page has a fingerprint.
        var computed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.Sha256 != null || string.IsNullOrWhiteSpace(row.SourcePath) ||
                !Path.IsPathFullyQualified(row.SourcePath) || !File.Exists(row.SourcePath)) continue;
            if (!computed.TryGetValue(row.SourcePath, out var hash))
            {
                try
                {
                    var before = new FileInfo(row.SourcePath);
                    var originalLength = before.Length;
                    var originalTicks = before.LastWriteTimeUtc.Ticks;
                    await using var stream = new FileStream(row.SourcePath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                    before.Refresh();
                    if (before.Length != originalLength || before.LastWriteTimeUtc.Ticks != originalTicks) continue;
                    await SaveAttachmentHashAsync(row.SourcePath, originalLength, originalTicks, hash, ct);
                    computed[row.SourcePath] = hash;
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
            }
            rows[i] = row with { Sha256 = hash };
        }
        return rows;
    }

    public async Task<IReadOnlyList<ExtractedAttachmentText>> LoadMcpAttachmentTextAsync(
        Guid accountId, string folder, string id, string name, string? sourcePath,
        CancellationToken ct = default)
    {
        var rows = new List<ExtractedAttachmentText>();
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT entry_path,status,content_text FROM AttachmentContent WHERE account_id=$a AND folder_name=$f AND unique_id=$u AND attachment_name=$n" +
            (string.IsNullOrWhiteSpace(sourcePath) ? "" : " AND source_path=$p") + " ORDER BY entry_path;";
        command.Parameters.AddWithValue("$a", accountId.ToString());
        command.Parameters.AddWithValue("$f", folder);
        command.Parameters.AddWithValue("$u", id);
        command.Parameters.AddWithValue("$n", name);
        if (!string.IsNullOrWhiteSpace(sourcePath)) command.Parameters.AddWithValue("$p", sourcePath);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return rows;
    }
}
