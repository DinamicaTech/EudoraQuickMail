using Microsoft.Data.Sqlite;
using QuickMail.Helpers;
using QuickMail.Models;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace QuickMail.Services;

public partial class LocalStoreService
{
    public async Task RefreshLocalFolderCountsAsync(Guid accountId, CancellationToken ct = default)
        => await RefreshLocalFolderCountsCoreAsync(accountId, ct);

    public async Task RefreshAllLocalFolderCountsAsync(CancellationToken ct = default)
        => await RefreshLocalFolderCountsCoreAsync(null, ct);

    private async Task RefreshLocalFolderCountsCoreAsync(Guid? accountId, CancellationToken ct)
    {
        await using var conn = await OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = """
            DROP TABLE IF EXISTS temp.qm_folder_counts;
            CREATE TEMP TABLE qm_folder_counts (
                account_id TEXT NOT NULL,
                folder_name TEXT NOT NULL,
                message_count INTEGER NOT NULL,
                unread_count INTEGER NOT NULL,
                PRIMARY KEY (account_id, folder_name)
            ) WITHOUT ROWID;

            INSERT INTO qm_folder_counts(account_id,folder_name,message_count,unread_count)
            SELECT account_id,folder_name,COUNT(*),
                   COALESCE(SUM(CASE WHEN is_read=0 THEN 1 ELSE 0 END),0)
            FROM MessageSummary
            WHERE ($all=1 OR account_id=$aid)
            GROUP BY account_id,folder_name;

            UPDATE Folder SET
                message_count=COALESCE((SELECT c.message_count FROM qm_folder_counts c
                               WHERE c.account_id=Folder.account_id AND c.folder_name=Folder.full_name),0),
                unread_count=COALESCE((SELECT c.unread_count FROM qm_folder_counts c
                              WHERE c.account_id=Folder.account_id AND c.folder_name=Folder.full_name),0)
            WHERE ($all=1 OR account_id=$aid);

            DROP TABLE qm_folder_counts;
            """;
        command.Parameters.AddWithValue("$all", accountId.HasValue ? 0 : 1);
        command.Parameters.AddWithValue("$aid", accountId?.ToString() ?? string.Empty);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> ContainsPop3UidAsync(Guid accountId, string uidl, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM Pop3Receipt WHERE account_id=$aid AND uidl=$uidl);";
        cmd.Parameters.AddWithValue("$aid", accountId.ToString());
        cmd.Parameters.AddWithValue("$uidl", uidl);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0) != 0;
    }

    public Task SavePop3MessageAsync(string uidl, MailMessageDetail message, CancellationToken ct = default) =>
        SaveAuthoritativeMessageAsync(message, uidl, ct);

    public Task SaveLocalMessageAsync(MailMessageDetail message, CancellationToken ct = default) =>
        SaveAuthoritativeMessageAsync(message, null, ct);

    private async Task PreserveRuleDownloadedDocumentsAsync(MailMessageDetail detail)
    {
        await using var conn = await OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = "SELECT attachments_json FROM MessageDetail WHERE account_id=$aid AND folder_name=$fn " +
            "AND unique_id=$uid AND attachments_json LIKE '%\"DownloadedLinkKey\":\"%';";
        command.Parameters.AddWithValue("$aid", detail.AccountId.ToString());
        command.Parameters.AddWithValue("$fn", detail.FolderName);
        command.Parameters.AddWithValue("$uid", detail.MessageId);
        if (await command.ExecuteScalarAsync() is not string json) return;
        var stored = JsonSerializer.Deserialize<List<AttachmentMeta>>(json) ?? [];
        foreach (var item in stored.Where(a => !string.IsNullOrEmpty(a.DownloadedLinkKey)))
        {
            if (detail.Attachments.Any(a => a.DownloadedLinkKey == item.DownloadedLinkKey)) continue;
            if (!Path.IsPathFullyQualified(item.PartSpecifier ?? "") || !File.Exists(item.PartSpecifier)) continue;
            detail.Attachments.Add(new AttachmentModel
            {
                FileName = item.FileName, ContentType = item.ContentType, FileSize = item.FileSize,
                PartSpecifier = item.PartSpecifier, DownloadedLinkKey = item.DownloadedLinkKey,
            });
        }
        detail.HasAttachments = detail.Attachments.Any(a => !a.IsInline);
    }

    public async Task<bool> AddRuleDownloadedDocumentAsync(MailMessageDetail detail, string linkKey,
        string fileName, byte[] pdf, CancellationToken ct)
    {
        await PreserveRuleDownloadedDocumentsAsync(detail);
        if (detail.Attachments.Any(a => a.DownloadedLinkKey == linkKey)) return false;
        var attachment = new AttachmentModel
        {
            FileName = fileName, ContentType = "application/pdf", FileSize = pdf.LongLength,
            DownloadedLinkKey = linkKey, Content = pdf,
        };
        await MaterializePop3ResourcesAsync(new MailMessageDetail
        {
            Date = detail.Date, Attachments = [attachment],
        }, ct, "Downloaded");
        detail.Attachments.Add(attachment);
        detail.HasAttachments = true;
        await UpsertDetailAsync(detail);
        return true;
    }

    public async Task PreserveDownloadedDocumentsAfterImapMoveAsync(Guid accountId, string destinationFolder,
        IReadOnlyDictionary<string, string> uidMapping, CancellationToken ct)
    {
        foreach (var (oldUid, newUid) in uidMapping)
        {
            ct.ThrowIfCancellationRequested();
            if (oldUid == newUid) continue;
            var detail = await LoadDetailAsync(accountId, destinationFolder, oldUid);
            if (detail is null || !detail.Attachments.Any(a => a.DownloadedLinkKey is not null)) continue;
            detail.MessageId = newUid;
            await UpsertDetailAsync(detail);
        }
    }

    private async Task SaveAuthoritativeMessageAsync(MailMessageDetail message, string? uidl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message.MessageId)) throw new ArgumentException("MessageId is required.");
        if (string.IsNullOrWhiteSpace(message.FolderName)) throw new ArgumentException("FolderName is required.");
        var phase = Stopwatch.GetTimestamp();
        var timingDetails = $"account={message.AccountId}; attachments={message.Attachments.Count}";
        if (uidl is not null)
            await MaterializePop3ResourcesAsync(new MailMessageDetail
            {
                Date = message.Date,
                Attachments = message.Attachments.Where(a => a.DownloadedLinkKey is null).ToList(),
            }, ct);
        else
        {
            var pending = message.Attachments.Where(a => a.Content != null &&
                (string.IsNullOrWhiteSpace(a.PartSpecifier) || !Path.IsPathFullyQualified(a.PartSpecifier) || !File.Exists(a.PartSpecifier))).ToList();
            if (pending.Count > 0)
                await MaterializePop3ResourcesAsync(new MailMessageDetail { Date = message.Date, Attachments = pending }, ct, "Local");
        }
        await PreserveRuleDownloadedDocumentsAsync(message);
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: materialize attachments", Stopwatch.GetElapsedTime(phase), timingDetails);
        var attachmentJson = message.Attachments.Count == 0 ? null : JsonSerializer.Serialize(
            message.Attachments.Select(a => new
            {
                a.FileName, a.ContentType, a.FileSize, a.PartSpecifier, a.ContentId, a.IsInline, a.DownloadedLinkKey,
            }));
        var hasVisibleAttachments = message.Attachments.Any(a => !a.IsInline);
        phase = Stopwatch.GetTimestamp();
        await using var conn = await OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: open and begin transaction", Stopwatch.GetElapsedTime(phase), timingDetails);
        phase = Stopwatch.GetTimestamp();
        // A locally-authored message is authoritative. Ensure its folder is catalogued in the same
        // transaction so a scheduled message or draft can never exist in SQLite while remaining
        // invisible from the folder tree.
        await using (var folder = conn.CreateCommand())
        {
            folder.Transaction = tx;
            folder.CommandText = """
                INSERT OR IGNORE INTO Folder
                    (account_id,full_name,display_name,parent_id,kind,exclude_from_all_mail,
                     unread_count,message_count,sort_order,is_container)
                VALUES ($aid,$fn,$display,NULL,$kind,$exclude,0,0,0,0);
                """;
            folder.Parameters.AddWithValue("$aid", message.AccountId.ToString());
            folder.Parameters.AddWithValue("$fn", message.FolderName);
            folder.Parameters.AddWithValue("$display", message.FolderName.Split('/', '.')[^1]);
            var kind = message.FolderName.Equals("Draft", StringComparison.OrdinalIgnoreCase)
                || message.FolderName.Equals("Drafts", StringComparison.OrdinalIgnoreCase)
                    ? SpecialFolderKind.Drafts
                : message.FolderName.Equals("Scheduled", StringComparison.OrdinalIgnoreCase)
                    ? SpecialFolderKind.Scheduled
                : message.FolderName.Equals("Sent", StringComparison.OrdinalIgnoreCase)
                    ? SpecialFolderKind.Sent
                : message.FolderName.Equals("Trash", StringComparison.OrdinalIgnoreCase)
                    ? SpecialFolderKind.Trash
                : message.FolderName.Equals("RecoveryDeleted", StringComparison.OrdinalIgnoreCase)
                    ? SpecialFolderKind.RecoveryDeleted
                : message.FolderName.Equals("In", StringComparison.OrdinalIgnoreCase)
                  || message.FolderName.Equals("Inbox", StringComparison.OrdinalIgnoreCase)
                    ? SpecialFolderKind.Inbox
                : SpecialFolderKind.None;
            folder.Parameters.AddWithValue("$kind", (int)kind);
            folder.Parameters.AddWithValue("$exclude", kind is SpecialFolderKind.Drafts
                or SpecialFolderKind.Scheduled or SpecialFolderKind.Sent or SpecialFolderKind.Trash
                or SpecialFolderKind.RecoveryDeleted ? 1 : 0);
            await folder.ExecuteNonQueryAsync(ct);
        }
        await EnsureNotContainerAsync(conn, tx, message.AccountId, message.FolderName, allowMissing: true, ct);
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: ensure folder", Stopwatch.GetElapsedTime(phase), timingDetails);

        phase = Stopwatch.GetTimestamp();
        await using (var summary = conn.CreateCommand())
        {
            summary.Transaction = tx;
            summary.CommandText = """
                INSERT INTO MessageSummary
                    (unique_id,account_id,folder_name,from_disp,to_addr,subject,date_ticks,is_read,
                     preview_text,is_replied,is_forwarded,has_attachments,is_mailing_list,flag_id,internet_message_id,message_direction,notes)
                VALUES ($uid,$aid,$fn,$from,$to,$subject,$date,$read,$preview,$replied,$forwarded,$hasAttachments,$list,NULL,$imid,$direction,$notes)
                ON CONFLICT(unique_id,account_id,folder_name) DO UPDATE SET
                    from_disp=excluded.from_disp,to_addr=excluded.to_addr,subject=excluded.subject,notes=excluded.notes,
                    date_ticks=excluded.date_ticks,is_read=excluded.is_read,preview_text=excluded.preview_text,
                    has_attachments=excluded.has_attachments,
                    internet_message_id=excluded.internet_message_id,
                    message_direction=CASE WHEN excluded.message_direction=0 THEN message_direction ELSE excluded.message_direction END;
                """;
            AddMessageKey(summary, message);
            summary.Parameters.AddWithValue("$from", message.From ?? string.Empty);
            summary.Parameters.AddWithValue("$to", message.To ?? string.Empty);
            summary.Parameters.AddWithValue("$subject", message.Subject ?? string.Empty);
            summary.Parameters.AddWithValue("$notes", message.Notes ?? string.Empty);
            summary.Parameters.AddWithValue("$date", message.Date.UtcTicks);
            summary.Parameters.AddWithValue("$read", message.IsRead ? 1 : 0);
            summary.Parameters.AddWithValue("$preview", message.Preview ?? string.Empty);
            summary.Parameters.AddWithValue("$replied", message.IsReplied ? 1 : 0);
            summary.Parameters.AddWithValue("$forwarded", message.IsForwarded ? 1 : 0);
            summary.Parameters.AddWithValue("$hasAttachments", hasVisibleAttachments ? 1 : 0);
            summary.Parameters.AddWithValue("$list", message.IsMailingList ? 1 : 0);
            summary.Parameters.AddWithValue("$imid", message.InternetMessageId ?? string.Empty);
            summary.Parameters.AddWithValue("$direction", (int)message.Direction);
            await summary.ExecuteNonQueryAsync(ct);
        }
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: write summary", Stopwatch.GetElapsedTime(phase), timingDetails);

        phase = Stopwatch.GetTimestamp();
        await using (var detail = conn.CreateCommand())
        {
            detail.Transaction = tx;
            detail.CommandText = """
                INSERT INTO MessageDetail
                    (unique_id,account_id,folder_name,to_addr,cc,bcc,reply_to,plain_body,html_body,attachments_json,calendar_ics,raw_headers,draft_compose_mode,draft_spell_language)
                VALUES ($uid,$aid,$fn,$to,$cc,$bcc,$reply,$plain,$html,$attachments,NULL,$headers,$mode,$language)
                ON CONFLICT(unique_id,account_id,folder_name) DO UPDATE SET
                    to_addr=excluded.to_addr,cc=excluded.cc,bcc=excluded.bcc,reply_to=excluded.reply_to,
                    plain_body=excluded.plain_body,html_body=excluded.html_body,
                    attachments_json=excluded.attachments_json,calendar_ics=NULL,raw_headers=excluded.raw_headers,
                    draft_compose_mode=excluded.draft_compose_mode,
                    draft_spell_language=excluded.draft_spell_language;
                """;
            AddMessageKey(detail, message);
            detail.Parameters.AddWithValue("$to", message.To ?? string.Empty);
            detail.Parameters.AddWithValue("$cc", message.Cc ?? string.Empty);
            detail.Parameters.AddWithValue("$bcc", message.Bcc ?? string.Empty);
            detail.Parameters.AddWithValue("$reply", message.ReplyTo ?? string.Empty);
            detail.Parameters.AddWithValue("$plain", message.PlainTextBody ?? string.Empty);
            detail.Parameters.AddWithValue("$html", message.HtmlBody ?? string.Empty);
            detail.Parameters.AddWithValue("$attachments", (object?)attachmentJson ?? DBNull.Value);
            detail.Parameters.AddWithValue("$headers", message.RawHeaders ?? string.Empty);
            detail.Parameters.AddWithValue("$mode", (int)message.DraftComposeMode);
            detail.Parameters.AddWithValue("$language", message.DraftSpellLanguage ?? string.Empty);
            await detail.ExecuteNonQueryAsync(ct);
        }
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: write detail", Stopwatch.GetElapsedTime(phase), timingDetails);

        phase = Stopwatch.GetTimestamp();
        await using (var fts = conn.CreateCommand())
        {
            fts.Transaction = tx;
            fts.CommandText = """
                DELETE FROM LocalMessageFts
                 WHERE rowid IN (SELECT fts_rowid FROM LocalMessageFtsKey
                                  WHERE account_id=$aid AND unique_id=$uid AND folder_name=$fn);
                DELETE FROM LocalMessageFtsKey WHERE account_id=$aid AND unique_id=$uid AND folder_name=$fn;
                INSERT INTO LocalMessageFts
                    (account_id,unique_id,folder_name,from_addr,to_addr,cc_addr,subject,body_text)
                VALUES ($aid,$uid,$fn,$from,$to,$cc,$subject,$body);
                INSERT INTO LocalMessageFtsKey(account_id,unique_id,folder_name,fts_rowid)
                VALUES ($aid,$uid,$fn,last_insert_rowid());
                """;
            AddMessageKey(fts, message);
            fts.Parameters.AddWithValue("$from", message.From ?? string.Empty);
            fts.Parameters.AddWithValue("$to", message.To ?? string.Empty);
            fts.Parameters.AddWithValue("$cc", message.Cc ?? string.Empty);
            fts.Parameters.AddWithValue("$subject", message.Subject ?? string.Empty);
            fts.Parameters.AddWithValue("$body", string.IsNullOrWhiteSpace(message.PlainTextBody)
                ? message.HtmlBody ?? string.Empty : message.PlainTextBody);
            await fts.ExecuteNonQueryAsync(ct);
        }
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: update search index", Stopwatch.GetElapsedTime(phase), timingDetails);

        if (uidl is not null)
        {
            await using var receipt = conn.CreateCommand();
            receipt.Transaction = tx;
            receipt.CommandText = """
                INSERT INTO Pop3Receipt(account_id,uidl,unique_id,received_utc)
                VALUES($aid,$uidl,$uid,$now) ON CONFLICT(account_id,uidl) DO NOTHING;
                """;
            receipt.Parameters.AddWithValue("$aid", message.AccountId.ToString());
            receipt.Parameters.AddWithValue("$uidl", uidl);
            receipt.Parameters.AddWithValue("$uid", message.MessageId);
            receipt.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
            await receipt.ExecuteNonQueryAsync(ct);
        }
        phase = Stopwatch.GetTimestamp();
        await UpdateFolderCountsAsync(conn, tx, message.AccountId, message.FolderName, ct);
        await tx.CommitAsync(ct);
        if (uidl is not null)
            PerformanceLogService.Record("POP3 store: update counts and commit", Stopwatch.GetElapsedTime(phase), timingDetails);
    }

    private async Task MaterializePop3ResourcesAsync(MailMessageDetail message, CancellationToken ct, string attachmentCategory = "Received")
    {
        var profileDir = Path.GetDirectoryName(_dbPath)
            ?? throw new InvalidOperationException("The QuickMail data folder is not available.");
        foreach (var attachment in message.Attachments)
        {
            ct.ThrowIfCancellationRequested();
            if (attachment.Content is null)
                throw new InvalidDataException($"POP3 resource '{attachment.FileName}' has no decoded content.");

            var category = attachment.IsInline ? "Embedded" : attachmentCategory;
            var year = message.Date == DateTimeOffset.MinValue ? DateTime.Now.Year : message.Date.Year;
            var directory = Path.Combine(profileDir, "Attachments", category, year.ToString());
            Directory.CreateDirectory(directory);
            var safeName = SanitizeAttachmentFileName(attachment.FileName);
            var hash = Convert.ToHexString(SHA256.HashData(attachment.Content)).ToLowerInvariant();
            var path = attachment.IsInline
                ? await MaterializeHashedResourceAsync(directory, safeName, attachment.Content, hash, ct)
                : await MaterializeFriendlyAttachmentAsync(directory, safeName, attachment.Content, hash, ct);
            attachment.PartSpecifier = path;
            attachment.FileSize = attachment.Content.LongLength;
            attachment.Content = null;
        }
    }

    private static async Task<string> MaterializeHashedResourceAsync(
        string directory, string safeName, byte[] content, string hash, CancellationToken ct)
    {
        var path = Path.Combine(directory, $"{hash[..16]}-{safeName}");
        if (!File.Exists(path)) await WriteFileAtomicallyAsync(path, content, ct);
        return path;
    }

    private static async Task<string> MaterializeFriendlyAttachmentAsync(
        string directory, string safeName, byte[] content, string contentHash, CancellationToken ct)
    {
        var stem = Path.GetFileNameWithoutExtension(safeName);
        var extension = Path.GetExtension(safeName);
        for (var ordinal = 1; ; ordinal++)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = ordinal == 1 ? safeName : $"{stem} ({ordinal}){extension}";
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path))
            {
                if (FileHashEquals(path, contentHash)) return path;
                continue;
            }

            if (await WriteFileAtomicallyAsync(path, content, ct)) return path;
            // Another receive operation won the same name between Exists and Move. Re-evaluate it:
            // identical content is reused; different content advances to the next ordinal.
            if (FileHashEquals(path, contentHash)) return path;
        }
    }

    private static async Task<bool> WriteFileAtomicallyAsync(string path, byte[] content, CancellationToken ct)
    {
        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, content, ct);
            File.Move(temporaryPath, path, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static bool FileHashEquals(string path, string expectedHash)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream))
                .Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string SanitizeAttachmentFileName(string? fileName)
    {
        var value = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "attachment.bin" : fileName);
        foreach (var invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
        value = value.Trim();
        if (value.Length == 0) value = "attachment.bin";
        return value.Length <= 160 ? value : value[..160];
    }

    /// <summary>
    /// Converts the former <c>{sha16}-{original name}</c> layout used for received attachments to
    /// Explorer-style names. Copies are created before the database transaction and the old files
    /// are deleted only after it commits, so interruption can leave an orphan but never a broken
    /// message reference. Embedded resources deliberately remain content-addressed.
    /// </summary>
    private void MigrateLegacyReceivedAttachmentNames(SqliteConnection connection)
    {
        var profileDir = Path.GetDirectoryName(_dbPath);
        if (string.IsNullOrWhiteSpace(profileDir)) return;
        var receivedRoot = Path.GetFullPath(Path.Combine(profileDir, "Attachments", "Received"));
        if (!Directory.Exists(receivedRoot)) return;

        var started = Stopwatch.GetTimestamp();
        var pathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var updates = new List<(long RowId, string Json)>();
        using (var select = connection.CreateCommand())
        {
            // The LIKE is deliberately broad enough for escaped JSON paths and both directory
            // separators, but avoids deserializing hundreds of thousands of message rows that can
            // only contain Eudora links, IMAP part ids or no received attachment at all.
            select.CommandText = """
                SELECT rowid,attachments_json FROM MessageDetail
                 WHERE attachments_json IS NOT NULL
                   AND attachments_json LIKE '%Attachments%Received%';
                """;
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var rowId = reader.GetInt64(0);
                var json = reader.GetString(1);
                List<AttachmentMeta>? attachments;
                try { attachments = JsonSerializer.Deserialize<List<AttachmentMeta>>(json); }
                catch { continue; }
                if (attachments == null) continue;

                var changed = false;
                for (var index = 0; index < attachments.Count; index++)
                {
                    var attachment = attachments[index];
                    if (attachment.IsInline || string.IsNullOrWhiteSpace(attachment.PartSpecifier)) continue;
                    if (!TryResolveLegacyReceivedPath(attachment.PartSpecifier, receivedRoot,
                            out var oldPath, out var originalName, out var contentHash)) continue;

                    if (!pathMap.TryGetValue(oldPath, out var newPath))
                    {
                        try
                        {
                            newPath = AllocateFriendlyMigrationPath(oldPath, originalName, contentHash);
                            pathMap[oldPath] = newPath;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            LogService.Log($"Received attachment rename skipped for {oldPath}", ex);
                            continue;
                        }
                    }
                    attachments[index] = attachment with { PartSpecifier = newPath };
                    changed = true;
                }
                if (changed) updates.Add((rowId, JsonSerializer.Serialize(attachments)));
            }
        }

        if (updates.Count == 0) return;
        using (var transaction = connection.BeginTransaction())
        {
            using var updateDetail = connection.CreateCommand();
            updateDetail.Transaction = transaction;
            updateDetail.CommandText = "UPDATE MessageDetail SET attachments_json=$json WHERE rowid=$rowid;";
            var jsonParameter = updateDetail.Parameters.Add("$json", SqliteType.Text);
            var rowParameter = updateDetail.Parameters.Add("$rowid", SqliteType.Integer);
            foreach (var update in updates)
            {
                jsonParameter.Value = update.Json;
                rowParameter.Value = update.RowId;
                updateDetail.ExecuteNonQuery();
            }

            foreach (var mapping in pathMap)
            {
                using var updateIndex = connection.CreateCommand();
                updateIndex.Transaction = transaction;
                updateIndex.CommandText = "UPDATE AttachmentContent SET source_path=$new WHERE source_path=$old;";
                updateIndex.Parameters.AddWithValue("$new", mapping.Value);
                updateIndex.Parameters.AddWithValue("$old", mapping.Key);
                updateIndex.ExecuteNonQuery();

                using var migrateHash = connection.CreateCommand();
                migrateHash.Transaction = transaction;
                migrateHash.CommandText = """
                    INSERT OR REPLACE INTO AttachmentFileHashCache
                        (source_path,file_length,last_write_utc_ticks,sha256)
                    SELECT $new,file_length,last_write_utc_ticks,sha256
                      FROM AttachmentFileHashCache WHERE source_path=$old;
                    DELETE FROM AttachmentFileHashCache WHERE source_path=$old;
                    """;
                migrateHash.Parameters.AddWithValue("$new", mapping.Value);
                migrateHash.Parameters.AddWithValue("$old", mapping.Key);
                migrateHash.ExecuteNonQuery();
            }
            transaction.Commit();
        }

        foreach (var mapping in pathMap)
        {
            try
            {
                if (!mapping.Key.Equals(mapping.Value, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(mapping.Value) && File.Exists(mapping.Key))
                    File.Delete(mapping.Key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogService.Log($"Old received attachment could not be removed: {mapping.Key}", ex);
            }
        }
        PerformanceLogService.Record("SQLite migration: friendly received attachment names",
            Stopwatch.GetElapsedTime(started), $"files={pathMap.Count}; detailRows={updates.Count}");
    }

    private static bool TryResolveLegacyReceivedPath(string value, string receivedRoot,
        out string oldPath, out string originalName, out string contentHash)
    {
        oldPath = originalName = contentHash = string.Empty;
        if (!Path.IsPathFullyQualified(value)) return false;
        try { oldPath = Path.GetFullPath(value); }
        catch { return false; }
        var rootPrefix = receivedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!oldPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(oldPath)) return false;

        var storedName = Path.GetFileName(oldPath);
        if (storedName.Length <= 17 || storedName[16] != '-') return false;
        var prefix = storedName[..16];
        if (prefix.Any(character => !Uri.IsHexDigit(character))) return false;
        try
        {
            using var stream = File.OpenRead(oldPath);
            contentHash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (!contentHash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        originalName = SanitizeAttachmentFileName(storedName[17..]);
        return true;
    }

    private static string AllocateFriendlyMigrationPath(
        string oldPath, string originalName, string contentHash)
    {
        var directory = Path.GetDirectoryName(oldPath)!;
        var stem = Path.GetFileNameWithoutExtension(originalName);
        var extension = Path.GetExtension(originalName);
        for (var ordinal = 1; ; ordinal++)
        {
            var candidateName = ordinal == 1 ? originalName : $"{stem} ({ordinal}){extension}";
            var candidate = Path.Combine(directory, candidateName);
            if (File.Exists(candidate))
            {
                if (FileHashEquals(candidate, contentHash)) return candidate;
                continue;
            }
            try
            {
                File.Copy(oldPath, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                if (FileHashEquals(candidate, contentHash)) return candidate;
            }
        }
    }

    private static void AddMessageKey(SqliteCommand command, MailMessageDetail message)
    {
        command.Parameters.AddWithValue("$uid", message.MessageId);
        command.Parameters.AddWithValue("$aid", message.AccountId.ToString());
        command.Parameters.AddWithValue("$fn", message.FolderName);
    }

    public Task<LocalSearchResult> SearchLocalMessagesAsync(LocalSearchQuery query, CancellationToken ct = default) =>
        SearchLocalMessagesCoreAsync(query, countTotal: true, ct);

    public async Task<LocalSearchPage> SearchLocalMessagesPageAsync(LocalSearchQuery query,
        CancellationToken ct = default)
    {
        var limit = Math.Clamp(query.Limit, 1, 100);
        var result = await SearchLocalMessagesCoreAsync(query with { Limit = limit + 1 },
            countTotal: false, ct);
        return new LocalSearchPage(result.Messages.Take(limit).ToArray(), result.Messages.Count > limit);
    }

    public async Task<LocalSearchPage> LoadLocalPageWithoutCountAsync(Guid? accountId,
        string? folderName, int limit, int offset, CancellationToken ct = default,
        IReadOnlyCollection<Guid>? accountIds = null,
        IReadOnlyCollection<LocalFolderScope>? excludedFolderScopes = null)
    {
        limit = Math.Clamp(limit, 1, 100);
        var result = await LoadLocalPageCoreAsync(accountId, folderName, limit + 1, offset,
            LocalSearchSort.NewestFirst, false, ct, accountIds, excludedFolderScopes,
            null, null, countTotal: false);
        return new LocalSearchPage(result.Messages.Take(limit).ToArray(), result.Messages.Count > limit);
    }

    private async Task<LocalSearchResult> SearchLocalMessagesCoreAsync(LocalSearchQuery query,
        bool countTotal, CancellationToken ct)
    {
        var totalStarted = Stopwatch.GetTimestamp();
        if (string.IsNullOrWhiteSpace(query.Text) && query.DateFrom == null && query.DateToExclusive == null &&
            query.HasAttachments == null && query.AttachmentExtension == null && query.FolderName == null &&
            !query.ExcludeFutureReminders) return new LocalSearchResult([], 0);
        var parsed = QuickSearchParser.Parse(query.Text);
        var terms = parsed.Groups.SelectMany(g => g.Alternatives).ToList();
        var flagOnly = terms.Count > 0 && terms.All(term => term.Field == QuickSearchField.Flagged);
        var detail = $"kind={(flagOnly ? "flags" : "general")}; terms={terms.Count}; " +
                     $"folder={query.FolderName ?? "(scoped)"}; scopes={query.FolderScopes?.Count ?? 0}; " +
                     $"accountScope={query.AccountId?.ToString() ?? (query.AccountIds?.Count.ToString() ?? "all")}";
        var requiresFts = terms.Any(t => t.Field is QuickSearchField.Any or QuickSearchField.To
            or QuickSearchField.From or QuickSearchField.Cc or QuickSearchField.Subject
            or QuickSearchField.Body);
        var requiresDetail = terms.Any(t => t.Field is QuickSearchField.AttachmentCount
            or QuickSearchField.AttachmentName);
        var needsFtsRows = requiresFts && (QuickSearchParser.HasSlowWildcard(query.Text)
            || query.Sort == LocalSearchSort.Relevance);
        var ftsJoin = needsFtsRows
            ? "LEFT JOIN LocalMessageFtsKey k ON k.account_id=s.account_id AND k.unique_id=s.unique_id AND k.folder_name=s.folder_name LEFT JOIN LocalMessageFts f ON f.rowid=k.fts_rowid"
            : string.Empty;
        var detailJoin = requiresDetail
            ? "LEFT JOIN MessageDetail d ON d.account_id=s.account_id AND d.unique_id=s.unique_id AND d.folder_name=s.folder_name"
            : string.Empty;
        var limit = Math.Clamp(query.Limit, 1, LocalMailConstants.MaxRenderedMessages);
        var accountFilter = BuildAccountFilter("s.", query.AccountId, query.AccountIds);
        var folderFilter = !string.IsNullOrWhiteSpace(query.FolderName)
            ? query.IncludeDescendants ? " AND (s.folder_name=$fn OR (s.folder_name >= $ds AND s.folder_name < $de))" : " AND s.folder_name=$fn"
            : string.Empty;
        var folderScopesFilter = BuildFolderScopesFilter("s.", query.FolderScopes);
        var order = query.Sort switch
        {
            LocalSearchSort.OldestFirst => "s.date_ticks ASC",
            LocalSearchSort.Relevance when requiresFts => "bm25(LocalMessageFts)",
            LocalSearchSort.FromAscending => "s.from_disp COLLATE NOCASE ASC",
            LocalSearchSort.FromDescending => "s.from_disp COLLATE NOCASE DESC",
            LocalSearchSort.ToAscending => "s.to_addr COLLATE NOCASE ASC",
            LocalSearchSort.ToDescending => "s.to_addr COLLATE NOCASE DESC",
            LocalSearchSort.NotesAscending => "s.notes COLLATE NOCASE ASC",
            LocalSearchSort.NotesDescending => "s.notes COLLATE NOCASE DESC",
            LocalSearchSort.SubjectAscending => "s.subject COLLATE NOCASE ASC",
            LocalSearchSort.SubjectDescending => "s.subject COLLATE NOCASE DESC",
            LocalSearchSort.ReadAscending => "s.is_read ASC, s.date_ticks DESC",
            LocalSearchSort.ReadDescending => "s.is_read DESC, s.date_ticks DESC",
            LocalSearchSort.AttachmentsFirst => "s.has_attachments DESC, s.date_ticks DESC",
            LocalSearchSort.AttachmentsLast => "s.has_attachments ASC, s.date_ticks DESC",
            LocalSearchSort.DirectionAscending => "s.message_direction ASC, s.date_ticks DESC",
            LocalSearchSort.DirectionDescending => "s.message_direction DESC, s.date_ticks DESC",
            _ => "s.date_ticks DESC, s.rowid DESC",
        };
        var stageStarted = Stopwatch.GetTimestamp();
        await using var conn = await OpenAsync();
        await PopulateFolderScopesAsync(conn, query.FolderScopes, ct);
        await PopulateExcludedFolderScopesAsync(conn, query.ExcludedFolderScopes, ct);
        // ExecuteScalarAsync is synchronous in SQLite; interrupt the native VM when cancelled.
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
        ct.ThrowIfCancellationRequested();
        PerformanceLogService.Record("Search SQLite: open and prepare scope",
            Stopwatch.GetElapsedTime(stageStarted), detail);
        await using var predicateCommand = conn.CreateCommand();
        var predicate = BuildQuickSearchPredicate(parsed, predicateCommand, query.SearchAttachmentContent);
        var filters = new List<string>();
        if (query.DateFrom != null) filters.Add("s.date_ticks >= $mcpFrom");
        if (query.DateToExclusive != null) filters.Add("s.date_ticks < $mcpTo");
        if (query.HasAttachments != null) filters.Add("s.has_attachments = $mcpHasAttachments");
        if (query.AttachmentExtension != null)
            filters.Add("EXISTS(SELECT 1 FROM MessageDetail md JOIN json_each(CASE WHEN json_valid(md.attachments_json) THEN md.attachments_json ELSE '[]' END) j ON 1=1 WHERE md.account_id=s.account_id AND md.unique_id=s.unique_id AND md.folder_name=s.folder_name AND COALESCE(json_extract(j.value,'$.IsInline'),0)=0 AND lower(json_extract(j.value,'$.FileName')) LIKE $mcpExtension)");
        if (query.ExcludeFutureReminders)
            filters.Add("NOT (s.date_ticks > $mcpNow AND (s.subject LIKE 'Reminder:%' OR s.subject LIKE 'Follow up:%' OR s.subject LIKE 'Repetition:%'))");
        var extraFilters = filters.Count == 0 ? "" : " AND " + string.Join(" AND ", filters);
        var offset = Math.Max(0, query.Offset);
        var messages = new List<MailMessageSummary>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.unique_id,s.account_id,s.folder_name,s.internet_message_id,s.from_disp,s.to_addr,
                   s.subject,s.date_ticks,s.is_read,s.preview_text,s.is_replied,s.is_forwarded,
                   s.has_attachments,s.is_mailing_list,s.flag_id,s.message_direction,s.notes
            FROM MessageSummary s
            {ftsJoin}
            {detailJoin}
            WHERE ({predicate}){accountFilter}{folderFilter}{folderScopesFilter}{BuildExcludedFolderScopesFilter("s.", query.ExcludedFolderScopes)}{extraFilters}
            ORDER BY {order} LIMIT $limit OFFSET $offset;
            """;
        CopyParameters(predicateCommand, cmd);
        AddScopeParameters(cmd, query);
        AddMcpSearchParameters(cmd, query);
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);
        stageStarted = Stopwatch.GetTimestamp();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            PerformanceLogService.Record("Search SQLite: execute page query",
                Stopwatch.GetElapsedTime(stageStarted), $"{detail}; limit={limit}");
            stageStarted = Stopwatch.GetTimestamp();
            while (await reader.ReadAsync(ct)) messages.Add(ReadLocalSummary(reader));
            PerformanceLogService.Record("Search SQLite: materialize page rows",
                Stopwatch.GetElapsedTime(stageStarted), $"{detail}; rows={messages.Count}");
        }
        ct.ThrowIfCancellationRequested();
        if (!countTotal)
        {
            PerformanceLogService.Record("Search SQLite: uncounted page",
                Stopwatch.GetElapsedTime(totalStarted), $"{detail}; rows={messages.Count}");
            return new LocalSearchResult(messages, -1);
        }
        long total;
        if (messages.Count < limit && (offset == 0 || messages.Count > 0))
        {
            // A short page already gives the exact total. An empty page beyond offset zero does
            // not: messages may have disappeared since navigation, so retain the count fallback.
            total = (long)offset + messages.Count;
            PerformanceLogService.Marker("Search SQLite: count inferred from page", $"{detail}; total={total}");
        }
        else
        {
            await using var count = conn.CreateCommand();
            CopyParameters(predicateCommand, count);
            count.CommandText = $"""
                SELECT count(*) FROM MessageSummary s
                {ftsJoin}
                {detailJoin}
                WHERE ({predicate}){accountFilter}{folderFilter}{folderScopesFilter}{BuildExcludedFolderScopesFilter("s.", query.ExcludedFolderScopes)}{extraFilters};
                """;
            AddScopeParameters(count, query);
            AddMcpSearchParameters(count, query);
            stageStarted = Stopwatch.GetTimestamp();
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct) ?? 0);
            PerformanceLogService.Record("Search SQLite: count matches",
                Stopwatch.GetElapsedTime(stageStarted), $"{detail}; total={total}");
        }
        PerformanceLogService.Record("Search SQLite: total quick search",
            Stopwatch.GetElapsedTime(totalStarted), $"{detail}; rows={messages.Count}; total={total}");
        return new LocalSearchResult(messages, total);
    }

    private const int InlineFolderScopeLimit = 32;

    private static List<LocalFolderScope> EffectiveFolderScopes(IReadOnlyCollection<LocalFolderScope> scopes) =>
        scopes.Distinct()
            .Where(candidate => !scopes.Any(parent => parent.AccountId == candidate.AccountId &&
                parent.IncludeDescendants && candidate.FolderName.StartsWith(
                    parent.FolderName.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private static string BuildFolderScopesFilter(string prefix, IReadOnlyCollection<LocalFolderScope>? scopes)
    {
        if (scopes is not { Count: > 0 }) return string.Empty;
        var effective = EffectiveFolderScopes(scopes);
        if (effective.Count <= InlineFolderScopeLimit)
        {
            var alternatives = effective.Select((scope, index) => scope.IncludeDescendants
                ? $"({prefix}account_id=$fsa{index} AND ({prefix}folder_name=$fsn{index} OR " +
                  $"({prefix}folder_name >= $fsd{index} AND {prefix}folder_name < $fse{index})))"
                : $"({prefix}account_id=$fsa{index} AND {prefix}folder_name=$fsn{index})");
            // Small canonical selections (notably In and the F flag command) become direct indexed
            // seeks. Large trees retain the temp-table strategy to stay below SQLite's expression
            // depth limit.
            return " AND (" + string.Join(" OR ", alternatives) + ")";
        }
        // A canonical root can project thousands of physical folders. Expanding those scopes as
        // one OR expression hits SQLite's default expression-depth limit (1000) before the query
        // can run. The scopes are instead materialized once per connection and matched as rows.
        return $"""
             AND EXISTS(SELECT 1 FROM temp.QuickMailFolderScope qfs
                         WHERE qfs.account_id={prefix}account_id
                           AND (qfs.folder_name={prefix}folder_name OR
                                (qfs.include_descendants=1 AND
                                 {prefix}folder_name >= qfs.folder_name || '/' AND
                                 {prefix}folder_name <  qfs.folder_name || '0')))
            """;
    }

    private static async Task PopulateFolderScopesAsync(SqliteConnection connection,
        IReadOnlyCollection<LocalFolderScope>? scopes, CancellationToken ct)
    {
        if (scopes is not { Count: > 0 }) return;
        var effectiveScopes = EffectiveFolderScopes(scopes);
        if (effectiveScopes.Count <= InlineFolderScopeLimit) return;
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                CREATE TEMP TABLE IF NOT EXISTS QuickMailFolderScope(
                    account_id TEXT NOT NULL,
                    folder_name TEXT NOT NULL,
                    include_descendants INTEGER NOT NULL,
                    PRIMARY KEY(account_id,folder_name,include_descendants)) WITHOUT ROWID;
                DELETE FROM temp.QuickMailFolderScope;
                """;
            await setup.ExecuteNonQueryAsync(ct);
        }
        // A recursive parent scope already covers its physical descendants. Canonical roots loaded
        // from an Eudora tree can otherwise contribute well over a thousand redundant rows.
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT OR IGNORE INTO temp.QuickMailFolderScope(account_id,folder_name,include_descendants) VALUES($account,$folder,$descendants);";
        var account = insert.Parameters.Add("$account", SqliteType.Text);
        var folder = insert.Parameters.Add("$folder", SqliteType.Text);
        var descendants = insert.Parameters.Add("$descendants", SqliteType.Integer);
        foreach (var scope in effectiveScopes)
        {
            account.Value = scope.AccountId.ToString();
            folder.Value = scope.FolderName;
            descendants.Value = scope.IncludeDescendants ? 1 : 0;
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static string BuildExcludedFolderScopesFilter(string prefix,
        IReadOnlyCollection<LocalFolderScope>? scopes) => scopes is not { Count: > 0 } ? string.Empty :
        $" AND NOT EXISTS(SELECT 1 FROM temp.QuickMailExcludedFolderScope qfe WHERE qfe.account_id={prefix}account_id AND qfe.folder_name={prefix}folder_name)";

    private static async Task PopulateExcludedFolderScopesAsync(SqliteConnection connection,
        IReadOnlyCollection<LocalFolderScope>? scopes, CancellationToken ct)
    {
        if (scopes is not { Count: > 0 }) return;
        await using var setup = connection.CreateCommand();
        setup.CommandText = """
            CREATE TEMP TABLE IF NOT EXISTS QuickMailExcludedFolderScope(
                account_id TEXT NOT NULL, folder_name TEXT NOT NULL,
                PRIMARY KEY(account_id,folder_name)) WITHOUT ROWID;
            DELETE FROM temp.QuickMailExcludedFolderScope;
            """;
        await setup.ExecuteNonQueryAsync(ct);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var insert = connection.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = "INSERT OR IGNORE INTO temp.QuickMailExcludedFolderScope(account_id,folder_name) VALUES($account,$folder);";
        var account = insert.Parameters.Add("$account", SqliteType.Text);
        var folder = insert.Parameters.Add("$folder", SqliteType.Text);
        foreach (var scope in scopes.Distinct())
        {
            account.Value = scope.AccountId.ToString();
            folder.Value = scope.FolderName;
            await insert.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private static void AddMcpSearchParameters(SqliteCommand command, LocalSearchQuery query)
    {
        if (query.DateFrom != null) command.Parameters.AddWithValue("$mcpFrom", query.DateFrom.Value.UtcTicks);
        if (query.DateToExclusive != null) command.Parameters.AddWithValue("$mcpTo", query.DateToExclusive.Value.UtcTicks);
        if (query.HasAttachments != null) command.Parameters.AddWithValue("$mcpHasAttachments", query.HasAttachments.Value ? 1 : 0);
        if (query.AttachmentExtension != null) command.Parameters.AddWithValue("$mcpExtension", "%." + query.AttachmentExtension.ToLowerInvariant());
        if (query.ExcludeFutureReminders) command.Parameters.AddWithValue("$mcpNow", DateTimeOffset.UtcNow.UtcTicks);
    }

    private static string BuildQuickSearchPredicate(ParsedQuickSearch query, SqliteCommand command,
        bool searchAttachmentContent = false)
    {
        var groups = new List<string>(); var attachmentGroups = new List<string>(); var parameterIndex = 0;
        foreach (var group in query.Groups)
        {
            if (group.Alternatives.All(term => term.Field is QuickSearchField.Extension or QuickSearchField.SizeMb))
            {
                var choices = new List<string>();
                foreach (var term in group.Alternatives)
                    choices.Add(BuildAttachmentMetadataPredicate(term, command, "j.value", "$q" + parameterIndex++));
                attachmentGroups.Add("(" + string.Join(" OR ", choices) + ")");
                continue;
            }
            var alternatives = new List<string>();
            foreach (var term in group.Alternatives)
            {
                if (term.Field == QuickSearchField.Spam)
                {
                    alternatives.Add(SpamPredicate);
                    continue;
                }
                if (term.Field == QuickSearchField.Unread)
                {
                    alternatives.Add("s.is_read=0");
                    continue;
                }
                if (term.Field == QuickSearchField.Flagged)
                {
                    alternatives.Add("s.flag_id IS NOT NULL");
                    continue;
                }
                if (term.Field == QuickSearchField.Incoming)
                {
                    alternatives.Add($"s.message_direction={(int)MessageDirection.Incoming}");
                    continue;
                }
                if (term.Field == QuickSearchField.Outgoing)
                {
                    alternatives.Add($"s.message_direction={(int)MessageDirection.Outgoing}");
                    continue;
                }
                var p = "$q" + parameterIndex++;
                if (term.Field == QuickSearchField.AttachmentCount)
                {
                    if (!int.TryParse(term.Value, out var count) || count < 0)
                        throw new FormatException($"Invalid attachment count '{term.Value}'.");
                    command.Parameters.AddWithValue(p, count);
                    alternatives.Add($"COALESCE(json_array_length(d.attachments_json),0) {term.Operator} {p}");
                    continue;
                }
                if (term.Field == QuickSearchField.Date)
                {
                    var (start, end) = QuickSearchParser.ParseDateRange(term.Value);
                    if (term.Operator == "=")
                    {
                        command.Parameters.AddWithValue(p, start.UtcTicks);
                        command.Parameters.AddWithValue(p + "e", end.UtcTicks);
                        alternatives.Add($"(s.date_ticks >= {p} AND s.date_ticks < {p}e)");
                    }
                    else
                    {
                        var boundary = term.Operator is ">" or "<=" ? end.UtcTicks : start.UtcTicks;
                        command.Parameters.AddWithValue(p, boundary);
                        var op = term.Operator switch { ">" => ">=", "<=" => "<", _ => term.Operator };
                        alternatives.Add($"s.date_ticks {op} {p}");
                    }
                    continue;
                }
                if (term.Field is QuickSearchField.Extension or QuickSearchField.SizeMb)
                {
                    var attachmentFilter = BuildAttachmentMetadataPredicate(term, command, "j.value", p);
                    alternatives.Add($"(s.has_attachments=1 AND EXISTS(SELECT 1 FROM MessageDetail md " +
                        $"JOIN json_each(CASE WHEN json_valid(md.attachments_json) THEN md.attachments_json ELSE '[]' END) j " +
                        $"WHERE md.account_id=s.account_id AND md.unique_id=s.unique_id AND md.folder_name=s.folder_name " +
                        $"AND COALESCE(json_extract(j.value,'$.IsInline'),0)=0 AND {attachmentFilter}))");
                    continue;
                }

                var prefix = !term.Literal && term.Value.EndsWith('*') && term.Value.Count(ch => ch == '*') == 1
                    && !term.Value.Contains('?');
                var wildcard = !term.Literal && !prefix && (term.Value.Contains('?') || term.Value.Contains('*'));
                if ((prefix || wildcard) &&
                    term.Value.Count(ch => char.IsLetterOrDigit(ch)) < 3)
                    throw new FormatException("Wildcard searches require at least three letters or digits.");
                var escapedLike = EscapeLike(term.Value);
                var likeValue = "%" + (term.Literal ? escapedLike : escapedLike.Replace("*", "%").Replace("?", "_")) + "%";
                var quoted = "\"" + (prefix ? term.Value[..^1] : term.Value).Replace("\"", "\"\"") + "\"";
                var value = wildcard ? likeValue : prefix ? quoted + "*" : quoted;
                command.Parameters.AddWithValue(p, value);
                if (term.Field is QuickSearchField.AttachmentName or QuickSearchField.AttachmentContent)
                    command.Parameters.AddWithValue(p + "l", likeValue);
                string FieldPredicate(string column, string ftsColumn) => wildcard
                    ? $"{column} LIKE {p} ESCAPE '\\' COLLATE NOCASE"
                    : $"(s.account_id,s.unique_id,s.folder_name) IN (SELECT account_id,unique_id,folder_name FROM LocalMessageFts WHERE LocalMessageFts MATCH '{ftsColumn}:' || {p})";
                var notesPredicate = wildcard
                    ? $"s.notes LIKE {p} ESCAPE '\\' COLLATE NOCASE"
                    : $"(s.account_id,s.unique_id,s.folder_name) IN (SELECT account_id,unique_id,folder_name FROM MessageNotesFts WHERE MessageNotesFts MATCH {p})";
                alternatives.Add(term.Field switch
                {
                    QuickSearchField.To => FieldPredicate("f.to_addr", "to_addr"),
                    QuickSearchField.From => FieldPredicate("f.from_addr", "from_addr"),
                    QuickSearchField.Cc => FieldPredicate("f.cc_addr", "cc_addr"),
                    QuickSearchField.Subject => FieldPredicate("f.subject", "subject"),
                    QuickSearchField.Notes => notesPredicate,
                    QuickSearchField.Body => FieldPredicate("f.body_text", "body_text"),
                    QuickSearchField.AttachmentName =>
                        $"(EXISTS(SELECT 1 FROM json_each(d.attachments_json) j WHERE json_extract(j.value,'$.FileName') LIKE {p}l ESCAPE '\\' COLLATE NOCASE) OR EXISTS(SELECT 1 FROM AttachmentContent ac WHERE ac.account_id=s.account_id AND ac.unique_id=s.unique_id AND ac.folder_name=s.folder_name AND ac.entry_path LIKE {p}l ESCAPE '\\' COLLATE NOCASE))",
                    QuickSearchField.AttachmentContent => wildcard
                        ? $"(s.has_attachments=1 AND (s.account_id,s.unique_id,s.folder_name) IN " +
                          $"(SELECT ac.account_id,ac.unique_id,ac.folder_name FROM AttachmentContent ac " +
                          $"WHERE ac.status='indexed' AND ac.content_text LIKE {p}l ESCAPE '\\' COLLATE NOCASE))"
                        : $"(s.has_attachments=1 AND (s.account_id,s.unique_id,s.folder_name) IN " +
                          $"(SELECT ac.account_id,ac.unique_id,ac.folder_name FROM AttachmentContent ac " +
                          $"WHERE ac.status='indexed' AND ac.fts_rowid IN " +
                          $"(SELECT rowid FROM AttachmentContentFts WHERE AttachmentContentFts MATCH 'content_text:' || {p})))",
                    _ => wildcard
                        ? $"(f.from_addr LIKE {p} ESCAPE '\\' COLLATE NOCASE OR f.to_addr LIKE {p} ESCAPE '\\' COLLATE NOCASE OR f.cc_addr LIKE {p} ESCAPE '\\' COLLATE NOCASE OR f.subject LIKE {p} ESCAPE '\\' COLLATE NOCASE OR f.body_text LIKE {p} ESCAPE '\\' COLLATE NOCASE OR {notesPredicate})"
                        // Combining the composite-key IN clauses with OR makes SQLite scan all
                        // summaries in the account scope. Resolve each FTS hit through the existing
                        // primary key and union rowids, so the outer query seeks only matching rows.
                        // UNION also prevents a match in both body and Notes from duplicating mail.
                        : $"s.rowid IN (" +
                          $"SELECT hit.rowid FROM MessageSummary hit WHERE (hit.account_id,hit.unique_id,hit.folder_name) IN " +
                          $"(SELECT account_id,unique_id,folder_name FROM LocalMessageFts WHERE LocalMessageFts MATCH {p}) UNION " +
                          $"SELECT hit.rowid FROM MessageSummary hit WHERE (hit.account_id,hit.unique_id,hit.folder_name) IN " +
                          $"(SELECT account_id,unique_id,folder_name FROM MessageNotesFts WHERE MessageNotesFts MATCH {p})" +
                          (searchAttachmentContent ? $" UNION SELECT hit.rowid FROM MessageSummary hit WHERE (hit.account_id,hit.unique_id,hit.folder_name) IN " +
                              $"(SELECT ac.account_id,ac.unique_id,ac.folder_name FROM AttachmentContent ac WHERE ac.fts_rowid IN " +
                              $"(SELECT rowid FROM AttachmentContentFts WHERE AttachmentContentFts MATCH {p}))" : "") + ")",
                });
            }
            groups.Add("(" + string.Join(" OR ", alternatives) + ")");
        }
        if (attachmentGroups.Count > 0)
            groups.Add("(s.has_attachments=1 AND EXISTS(SELECT 1 FROM MessageDetail md " +
                "JOIN json_each(CASE WHEN json_valid(md.attachments_json) THEN md.attachments_json ELSE '[]' END) j " +
                "WHERE md.account_id=s.account_id AND md.unique_id=s.unique_id AND md.folder_name=s.folder_name " +
                "AND COALESCE(json_extract(j.value,'$.IsInline'),0)=0 AND " +
                string.Join(" AND ", attachmentGroups) + "))");
        return groups.Count == 0 ? "1=1" : string.Join(" AND ", groups);
    }

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    private static void CopyParameters(SqliteCommand source, SqliteCommand destination)
    { foreach (SqliteParameter p in source.Parameters) destination.Parameters.AddWithValue(p.ParameterName, p.Value); }
    private static void AddScopeParameters(SqliteCommand command, LocalSearchQuery query)
    {
        AddAccountParameters(command, query.AccountId, query.AccountIds);
        if (!string.IsNullOrWhiteSpace(query.FolderName)) command.Parameters.AddWithValue("$fn", query.FolderName);
        if (!string.IsNullOrWhiteSpace(query.FolderName) && query.IncludeDescendants) AddDescendantRange(command, query.FolderName);
        AddFolderScopeParameters(command, query.FolderScopes);
    }

    private static void AddFolderScopeParameters(SqliteCommand command,
        IReadOnlyCollection<LocalFolderScope>? scopes)
    {
        if (scopes is not { Count: > 0 }) return;
        var effective = EffectiveFolderScopes(scopes);
        if (effective.Count > InlineFolderScopeLimit) return;
        var index = 0;
        foreach (var scope in effective)
        {
            command.Parameters.AddWithValue("$fsa" + index, scope.AccountId.ToString());
            command.Parameters.AddWithValue("$fsn" + index, scope.FolderName);
            if (scope.IncludeDescendants)
            {
                command.Parameters.AddWithValue("$fsd" + index, scope.FolderName + "/");
                command.Parameters.AddWithValue("$fse" + index, scope.FolderName + "0");
            }
            index++;
        }
    }

    public async Task<LocalSearchResult> SearchLocalMessagesAdvancedAsync(AdvancedSearchQuery query, CancellationToken ct = default)
    {
        if (query.Criteria.Count == 0) return new LocalSearchResult([], 0);
        var predicates = new List<string>();
        await using var conn = await OpenAsync();
        await PopulateFolderScopesAsync(conn, query.FolderScopes, ct);
        await PopulateExcludedFolderScopesAsync(conn, query.ExcludedFolderScopes, ct);
        using var interrupt = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(conn.Handle));
        ct.ThrowIfCancellationRequested();
        await using var count = conn.CreateCommand();
        for (var i = 0; i < query.Criteria.Count; i++)
        {
            var criterion = query.Criteria[i];
            var join = i == 0 ? string.Empty : criterion.Join.Equals("OR", StringComparison.OrdinalIgnoreCase) ? " OR " : " AND ";
            var parameter = "$v" + i;
            string predicate;
            if (criterion.Field.Equals("Date", StringComparison.OrdinalIgnoreCase))
            {
                if (!DateTimeOffset.TryParse(criterion.Value, System.Globalization.CultureInfo.CurrentCulture,
                        System.Globalization.DateTimeStyles.AssumeLocal, out var date))
                    throw new FormatException($"Invalid date: {criterion.Value}");
                var start = new DateTimeOffset(date.Date, date.Offset).ToUniversalTime();
                var end = start.AddDays(1);
                predicate = criterion.Operator switch
                {
                    "<" => $"s.date_ticks < {parameter}",
                    "<=" => $"s.date_ticks < {parameter}",
                    ">" => $"s.date_ticks >= {parameter}",
                    ">=" => $"s.date_ticks >= {parameter}",
                    _ => $"s.date_ticks >= {parameter} AND s.date_ticks < {parameter}_end",
                };
                count.Parameters.AddWithValue(parameter,
                    criterion.Operator is "<=" or ">" ? end.UtcTicks : start.UtcTicks);
                if (criterion.Operator is not ("<" or "<=" or ">" or ">="))
                    count.Parameters.AddWithValue(parameter + "_end", end.UtcTicks);
            }
            else
            {
                var column = criterion.Field.ToLowerInvariant() switch
                {
                    "from" => "from_addr", "to" => "to_addr", "cc" => "cc_addr",
                    "subject" => "subject", _ => "body_text",
                };
                // MATCH stays inside an indexed subquery: SQLite cannot evaluate MATCH
                // across arbitrary OR branches, and joining UNINDEXED identity columns scans FTS.
                predicate = $"(s.account_id,s.unique_id,s.folder_name) IN (SELECT account_id,unique_id,folder_name FROM LocalMessageFts WHERE {column} MATCH {parameter})";
                count.Parameters.AddWithValue(parameter, "\"" + criterion.Value.Trim().Replace("\"", "\"\"") + "\"");
            }
            predicates.Add(join + "(" + predicate + ")");
        }
        var scope = string.Empty;
        scope += BuildAccountFilter("s.", query.AccountId, query.AccountIds);
        AddAccountParameters(count, query.AccountId, query.AccountIds);
        if (!string.IsNullOrWhiteSpace(query.FolderName))
        {
            scope += query.IncludeDescendants
                ? " AND (s.folder_name=$fn OR (s.folder_name >= $ds AND s.folder_name < $de))"
                : " AND s.folder_name=$fn";
            count.Parameters.AddWithValue("$fn", query.FolderName);
            if (query.IncludeDescendants) AddDescendantRange(count, query.FolderName);
        }
        scope += BuildFolderScopesFilter("s.", query.FolderScopes);
        AddFolderScopeParameters(count, query.FolderScopes);
        scope += BuildExcludedFolderScopesFilter("s.", query.ExcludedFolderScopes);
        var where = string.Concat(predicates);
        count.CommandText = $"SELECT count(*) FROM MessageSummary s WHERE ({where}){scope};";
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct) ?? 0);

        await using var cmd = conn.CreateCommand();
        foreach (SqliteParameter p in count.Parameters) cmd.Parameters.AddWithValue(p.ParameterName, p.Value);
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(query.Limit, 1, LocalMailConstants.MaxRenderedMessages));
        cmd.Parameters.AddWithValue("$offset", Math.Max(0, query.Offset));
        var order = query.Sort switch
        {
            LocalSearchSort.OldestFirst => "s.date_ticks ASC",
            LocalSearchSort.FromAscending => "s.from_disp COLLATE NOCASE ASC",
            LocalSearchSort.FromDescending => "s.from_disp COLLATE NOCASE DESC",
            LocalSearchSort.ToAscending => "s.to_addr COLLATE NOCASE ASC",
            LocalSearchSort.ToDescending => "s.to_addr COLLATE NOCASE DESC",
            LocalSearchSort.NotesAscending => "s.notes COLLATE NOCASE ASC",
            LocalSearchSort.NotesDescending => "s.notes COLLATE NOCASE DESC",
            LocalSearchSort.SubjectAscending => "s.subject COLLATE NOCASE ASC",
            LocalSearchSort.SubjectDescending => "s.subject COLLATE NOCASE DESC",
            LocalSearchSort.ReadAscending => "s.is_read ASC, s.date_ticks DESC",
            LocalSearchSort.ReadDescending => "s.is_read DESC, s.date_ticks DESC",
            LocalSearchSort.AttachmentsFirst => "s.has_attachments DESC, s.date_ticks DESC",
            LocalSearchSort.AttachmentsLast => "s.has_attachments ASC, s.date_ticks DESC",
            LocalSearchSort.DirectionAscending => "s.message_direction ASC, s.date_ticks DESC",
            LocalSearchSort.DirectionDescending => "s.message_direction DESC, s.date_ticks DESC",
            _ => "s.date_ticks DESC",
        };
        cmd.CommandText = $"""
            SELECT s.unique_id,s.account_id,s.folder_name,s.internet_message_id,s.from_disp,s.to_addr,
                   s.subject,s.date_ticks,s.is_read,s.preview_text,s.is_replied,s.is_forwarded,
                   s.has_attachments,s.is_mailing_list,s.flag_id,s.message_direction,s.notes
            FROM MessageSummary s
            WHERE ({where}){scope} ORDER BY {order} LIMIT $limit OFFSET $offset;
            """;
        var messages = new List<MailMessageSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) messages.Add(ReadLocalSummary(reader));
        return new LocalSearchResult(messages, total);
    }

    public Task<LocalSearchResult> LoadLocalPageAsync(Guid? accountId, string? folderName, int limit, int offset,
        LocalSearchSort sort = LocalSearchSort.NewestFirst, bool includeDescendants = false,
        CancellationToken ct = default, IReadOnlyCollection<Guid>? accountIds = null,
        IReadOnlyCollection<LocalFolderScope>? excludedFolderScopes = null, long? knownTotal = null,
        IReadOnlyCollection<LocalFolderScope>? folderScopes = null) =>
        LoadLocalPageCoreAsync(accountId, folderName, limit, offset, sort, includeDescendants,
            ct, accountIds, excludedFolderScopes, knownTotal, folderScopes, countTotal: true);

    private async Task<LocalSearchResult> LoadLocalPageCoreAsync(Guid? accountId, string? folderName,
        int limit, int offset, LocalSearchSort sort, bool includeDescendants, CancellationToken ct,
        IReadOnlyCollection<Guid>? accountIds, IReadOnlyCollection<LocalFolderScope>? excludedFolderScopes,
        long? knownTotal, IReadOnlyCollection<LocalFolderScope>? folderScopes, bool countTotal)
    {
        var totalStarted = Stopwatch.GetTimestamp();
        var detail = $"folder={folderName ?? "(all)"}; descendants={includeDescendants}; " +
                     $"sort={sort}; offset={offset}; accountScope={accountId?.ToString() ?? (accountIds?.Count.ToString() ?? "all")}";
        limit = Math.Clamp(limit, 1, LocalMailConstants.MaxRenderedMessages);
        offset = Math.Max(0, offset);
        var accountFilter = BuildAccountFilter(string.Empty, accountId, accountIds);
        var folderFilter = !string.IsNullOrWhiteSpace(folderName)
            ? includeDescendants ? " AND (folder_name=$fn OR (folder_name >= $ds AND folder_name < $de))" : " AND folder_name=$fn"
            : string.Empty;
        var scopesFilter = BuildFolderScopesFilter("MessageSummary.", folderScopes);
        var order = sort switch
        {
            LocalSearchSort.OldestFirst => "date_ticks ASC",
            LocalSearchSort.FromAscending => "from_disp COLLATE NOCASE ASC",
            LocalSearchSort.FromDescending => "from_disp COLLATE NOCASE DESC",
            LocalSearchSort.ToAscending => "to_addr COLLATE NOCASE ASC",
            LocalSearchSort.ToDescending => "to_addr COLLATE NOCASE DESC",
            LocalSearchSort.NotesAscending => "notes COLLATE NOCASE ASC",
            LocalSearchSort.NotesDescending => "notes COLLATE NOCASE DESC",
            LocalSearchSort.SubjectAscending => "subject COLLATE NOCASE ASC",
            LocalSearchSort.SubjectDescending => "subject COLLATE NOCASE DESC",
            LocalSearchSort.ReadAscending => "is_read ASC, date_ticks DESC",
            LocalSearchSort.ReadDescending => "is_read DESC, date_ticks DESC",
            LocalSearchSort.AttachmentsFirst => "has_attachments DESC, date_ticks DESC",
            LocalSearchSort.AttachmentsLast => "has_attachments ASC, date_ticks DESC",
            LocalSearchSort.DirectionAscending => "message_direction ASC, date_ticks DESC",
            LocalSearchSort.DirectionDescending => "message_direction DESC, date_ticks DESC",
            _ => "date_ticks DESC, rowid DESC",
        };
        var stageStarted = Stopwatch.GetTimestamp();
        await using var conn = await OpenAsync();
        await PopulateFolderScopesAsync(conn, folderScopes, ct);
        await PopulateExcludedFolderScopesAsync(conn, excludedFolderScopes, ct);
        var excludedFilter = BuildExcludedFolderScopesFilter("MessageSummary.", excludedFolderScopes);
        const string snoozeFilter = "";
        PerformanceLogService.Record("Folder SQLite: open connection",
            Stopwatch.GetElapsedTime(stageStarted), detail);

        long total;
        if (!countTotal)
        {
            total = -1;
        }
        else if (knownTotal.HasValue)
        {
            total = Math.Max(0, knownTotal.Value);
            PerformanceLogService.Record("Folder SQLite: use cached message count",
                TimeSpan.Zero, $"{detail}; total={total}");
        }
        else
        {
            await using var count = conn.CreateCommand();
            // Keep the exact folder and descendant range as two independent index seeks. Combining
            // them with OR made SQLite scan most of a large account on a cold cache (4-5 seconds to
            // count as few as 25 rows), despite idx_summary_account_folder_date being available.
            count.CommandText = includeDescendants && !string.IsNullOrWhiteSpace(folderName)
                ? $"""
                    SELECT COALESCE(SUM(amount), 0) FROM (
                        SELECT count(*) AS amount FROM MessageSummary
                        WHERE 1=1{accountFilter} AND folder_name=$fn{scopesFilter}{excludedFilter}{snoozeFilter}
                        UNION ALL
                        SELECT count(*) AS amount FROM MessageSummary
                        WHERE 1=1{accountFilter} AND folder_name >= $ds AND folder_name < $de{scopesFilter}{excludedFilter}{snoozeFilter}
                    );
                    """
                : $"SELECT count(*) FROM MessageSummary WHERE 1=1{accountFilter}{folderFilter}{scopesFilter}{excludedFilter}{snoozeFilter};";
            AddAccountParameters(count, accountId, accountIds);
            AddFolderScopeParameters(count, folderScopes);
            if (!string.IsNullOrWhiteSpace(folderName)) count.Parameters.AddWithValue("$fn", folderName);
            if (!string.IsNullOrWhiteSpace(folderName) && includeDescendants) AddDescendantRange(count, folderName);
            count.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
            stageStarted = Stopwatch.GetTimestamp();
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct) ?? 0);
            PerformanceLogService.Record("Folder SQLite: count matching messages",
                Stopwatch.GetElapsedTime(stageStarted), $"{detail}; total={total}");
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT unique_id,account_id,folder_name,internet_message_id,from_disp,to_addr,
                   subject,date_ticks,is_read,preview_text,is_replied,is_forwarded,
                   has_attachments,is_mailing_list,flag_id,message_direction,notes
            FROM MessageSummary WHERE 1=1{accountFilter}{folderFilter}{scopesFilter}{excludedFilter}{snoozeFilter}
            ORDER BY {order} LIMIT $limit OFFSET $offset;
            """;
        AddAccountParameters(cmd, accountId, accountIds);
        AddFolderScopeParameters(cmd, folderScopes);
        if (!string.IsNullOrWhiteSpace(folderName)) cmd.Parameters.AddWithValue("$fn", folderName);
        if (!string.IsNullOrWhiteSpace(folderName) && includeDescendants) AddDescendantRange(cmd, folderName);
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        var messages = new List<MailMessageSummary>();
        stageStarted = Stopwatch.GetTimestamp();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        PerformanceLogService.Record("Folder SQLite: execute page query",
            Stopwatch.GetElapsedTime(stageStarted), $"{detail}; limit={limit}");

        stageStarted = Stopwatch.GetTimestamp();
        while (await reader.ReadAsync(ct)) messages.Add(ReadLocalSummary(reader));
        PerformanceLogService.Record("Folder SQLite: materialize page rows",
            Stopwatch.GetElapsedTime(stageStarted), $"{detail}; rows={messages.Count}");
        PerformanceLogService.Record("Folder SQLite: total local page load",
            Stopwatch.GetElapsedTime(totalStarted), $"{detail}; rows={messages.Count}; total={total}");
        return new LocalSearchResult(messages, total);
    }

    private static void AddDescendantRange(SqliteCommand command, string folderName)
    {
        command.Parameters.AddWithValue("$ds", folderName + "/");
        command.Parameters.AddWithValue("$de", folderName + "0");
    }

    private static string BuildAccountFilter(string prefix, Guid? accountId, IReadOnlyCollection<Guid>? accountIds)
    {
        if (accountId.HasValue) return $" AND {prefix}account_id=$aid";
        if (accountIds is not { Count: > 0 }) return string.Empty;
        return $" AND {prefix}account_id IN ({string.Join(',', accountIds.Select((_, i) => "$a" + i))})";
    }

    private static void AddAccountParameters(SqliteCommand command, Guid? accountId, IReadOnlyCollection<Guid>? accountIds)
    {
        if (accountId.HasValue)
        {
            command.Parameters.AddWithValue("$aid", accountId.Value.ToString());
            return;
        }
        if (accountIds is null) return;
        var i = 0;
        foreach (var id in accountIds)
            command.Parameters.AddWithValue("$a" + i++, id.ToString());
    }

    private static void AddSearchParameters(SqliteCommand command, LocalSearchQuery query)
    {
        // Treat the search box as text, not as an FTS5 query-language console. Quoting also keeps
        // punctuation in addresses/subjects from producing syntax errors.
        command.Parameters.AddWithValue("$q", "\"" + query.Text.Trim().Replace("\"", "\"\"") + "\"");
        if (query.AccountId.HasValue) command.Parameters.AddWithValue("$aid", query.AccountId.Value.ToString());
        if (!string.IsNullOrWhiteSpace(query.FolderName)) command.Parameters.AddWithValue("$fn", query.FolderName);
        if (!string.IsNullOrWhiteSpace(query.FolderName) && query.IncludeDescendants)
            AddDescendantRange(command, query.FolderName);
    }

    private static MailMessageSummary ReadLocalSummary(SqliteDataReader reader) => new()
    {
        MessageId = reader.GetString(0), AccountId = Guid.Parse(reader.GetString(1)), FolderName = reader.GetString(2),
        InternetMessageId = reader.GetString(3), From = reader.GetString(4), To = reader.GetString(5),
        Notes = reader.GetString(16), Subject = reader.GetString(6), Date = new DateTimeOffset(reader.GetInt64(7), TimeSpan.Zero),
        IsRead = reader.GetInt64(8) != 0, Preview = reader.GetString(9), IsReplied = reader.GetInt64(10) != 0,
        IsForwarded = reader.GetInt64(11) != 0, HasAttachments = reader.GetInt64(12) != 0,
        IsMailingList = reader.GetInt64(13) != 0, FlagId = reader.IsDBNull(14) ? null : reader.GetString(14),
        Direction = reader.IsDBNull(15) ? MessageDirection.Unknown : (MessageDirection)reader.GetInt64(15),
    };

    public async Task<IReadOnlyList<FolderDomainSummary>> AnalyzeFolderDomainsAsync(
        FolderDomainAnalysisQuery query, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        var limit = Math.Clamp(query.Limit, 1, 100);
        var accountFilter = BuildAccountFilter("s.", query.AccountId, query.AccountIds);
        var folderFilter = !string.IsNullOrWhiteSpace(query.FolderName)
            ? query.IncludeDescendants
                ? " AND (s.folder_name=$fn OR (s.folder_name >= $ds AND s.folder_name < $de))"
                : " AND s.folder_name=$fn"
            : string.Empty;
        var folderScopesFilter = BuildFolderScopesFilter("s.", query.FolderScopes);
        var details = $"folder={query.FolderName ?? "(scoped)"}; descendants={query.IncludeDescendants}; " +
                      $"scopes={query.FolderScopes?.Count ?? 0}; accountScope=" +
                      $"{query.AccountId?.ToString() ?? (query.AccountIds?.Count.ToString() ?? "all")}; limit={limit}";

        await using var conn = await OpenAsync();
        await PopulateFolderScopesAsync(conn, query.FolderScopes, ct);
        await PopulateExcludedFolderScopesAsync(conn, query.ExcludedFolderScopes, ct);
        conn.CreateFunction("qm_sender_domain",
            (string? value) => SenderDomainExtractor.Extract(value), isDeterministic: true);

        await using var command = conn.CreateCommand();
        command.CommandText = $"""
            SELECT qm_sender_domain(s.from_disp) AS sender_domain, COUNT(*) AS message_count
            FROM MessageSummary s
            WHERE 1=1{accountFilter}{folderFilter}{folderScopesFilter}{BuildExcludedFolderScopesFilter("s.", query.ExcludedFolderScopes)}
            GROUP BY sender_domain
            ORDER BY message_count DESC, sender_domain COLLATE NOCASE ASC
            LIMIT $limit;
            """;
        AddAccountParameters(command, query.AccountId, query.AccountIds);
        if (!string.IsNullOrWhiteSpace(query.FolderName))
            command.Parameters.AddWithValue("$fn", query.FolderName);
        if (!string.IsNullOrWhiteSpace(query.FolderName) && query.IncludeDescendants)
            AddDescendantRange(command, query.FolderName);
        AddFolderScopeParameters(command, query.FolderScopes);
        command.Parameters.AddWithValue("$limit", limit);

        var result = new List<FolderDomainSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new FolderDomainSummary(reader.GetString(0), reader.GetInt64(1)));
        PerformanceLogService.Record("Folder analysis: sender domains",
            Stopwatch.GetElapsedTime(started), $"{details}; rows={result.Count}");
        return result;
    }

    public async Task MoveLocalMessagesAsync(Guid accountId, string sourceFolder, string destinationFolder,
        IReadOnlyCollection<string> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0 || sourceFolder.Equals(destinationFolder, StringComparison.OrdinalIgnoreCase)) return;
        var totalStarted = Stopwatch.GetTimestamp();
        var detail = $"messages={messageIds.Count}; source={sourceFolder}; destination={destinationFolder}";
        var stageStarted = Stopwatch.GetTimestamp();
        await using var conn = await OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await EnsureNotContainerAsync(conn, tx, accountId, destinationFolder, allowMissing: false, ct);
        PerformanceLogService.Record("Message move SQLite: open and validate destination",
            Stopwatch.GetElapsedTime(stageStarted), detail);
        stageStarted = Stopwatch.GetTimestamp();
        foreach (var id in messageIds)
        {
            // A previous move of the same local identity may already exist in Trash (for
            // example after an interrupted refresh). Make the move idempotent instead of letting
            // the destination primary key roll the transaction back and resurrect the source row.
            await ExecuteKeyMutationAsync(conn, tx,
                "DELETE FROM LocalMessageFts WHERE rowid IN " +
                "(SELECT fts_rowid FROM LocalMessageFtsKey WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid);",
                accountId, destinationFolder, id, destinationFolder, ct);
            await ExecuteKeyMutationAsync(conn, tx,
                "DELETE FROM AttachmentContentFts WHERE rowid IN " +
                "(SELECT fts_rowid FROM AttachmentContent WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid);",
                accountId, destinationFolder, id, destinationFolder, ct);
            foreach (var table in new[] { "LocalMessageFtsKey", "AttachmentContent", "MessageDetail", "MessageSummary" })
                await ExecuteKeyMutationAsync(conn, tx,
                    $"DELETE FROM {table} WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid;",
                    accountId, destinationFolder, id, destinationFolder, ct);

            foreach (var table in new[] { "MessageSummary", "MessageDetail" })
                await ExecuteKeyMutationAsync(conn, tx,
                    $"UPDATE {table} SET folder_name=$dest WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid;",
                    accountId, sourceFolder, id, destinationFolder, ct);
            await ExecuteKeyMutationAsync(conn, tx,
                "UPDATE LocalMessageFts SET folder_name=$dest WHERE rowid IN " +
                "(SELECT fts_rowid FROM LocalMessageFtsKey WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid);",
                accountId, sourceFolder, id, destinationFolder, ct);
            await ExecuteKeyMutationAsync(conn, tx,
                "UPDATE LocalMessageFtsKey SET folder_name=$dest WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid;",
                accountId, sourceFolder, id, destinationFolder, ct);
            await ExecuteKeyMutationAsync(conn, tx,
                "UPDATE AttachmentContent SET folder_name=$dest WHERE account_id=$aid AND folder_name=$source AND unique_id=$uid;",
                accountId, sourceFolder, id, destinationFolder, ct);
        }
        PerformanceLogService.Record("Message move SQLite: update message, search and attachment keys",
            Stopwatch.GetElapsedTime(stageStarted), detail);
        stageStarted = Stopwatch.GetTimestamp();
        await UpdateFolderCountsAsync(conn, tx, accountId, sourceFolder, ct);
        await UpdateFolderCountsAsync(conn, tx, accountId, destinationFolder, ct);
        PerformanceLogService.Record("Message move SQLite: refresh source and destination counts",
            Stopwatch.GetElapsedTime(stageStarted), detail);
        stageStarted = Stopwatch.GetTimestamp();
        await tx.CommitAsync(ct);
        PerformanceLogService.Record("Message move SQLite: commit",
            Stopwatch.GetElapsedTime(stageStarted), detail);
        PerformanceLogService.Record("Message move SQLite: total",
            Stopwatch.GetElapsedTime(totalStarted), detail);
    }

    public async Task DeleteLocalMessagesAsync(Guid accountId, string folderName,
        IReadOnlyCollection<string> messageIds, CancellationToken ct = default)
    {
        if (messageIds.Count == 0) return;
        await using var conn = await OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        // FTS5 cannot index its UNINDEXED identity columns. Deleting each id separately therefore
        // scanned the complete FTS table once per selected message (19 messages = 19 scans of
        // ~430k rows). One IN statement performs a single scan per bounded chunk.
        const int chunkSize = 400;
        var ids = messageIds.ToList();
        for (var offset = 0; offset < ids.Count; offset += chunkSize)
        {
            var chunk = ids.Skip(offset).Take(chunkSize).ToList();
            var placeholders = string.Join(',', Enumerable.Range(0, chunk.Count).Select(i => $"$u{i}"));
            await using var command = conn.CreateCommand();
            command.Transaction = tx;
            command.CommandText =
                $"DELETE FROM LocalMessageFts WHERE rowid IN (SELECT fts_rowid FROM LocalMessageFtsKey WHERE account_id=$aid AND folder_name=$source AND unique_id IN ({placeholders}));" +
                $"DELETE FROM LocalMessageFtsKey WHERE account_id=$aid AND folder_name=$source AND unique_id IN ({placeholders});" +
                $"DELETE FROM AttachmentContentFts WHERE rowid IN (SELECT fts_rowid FROM AttachmentContent WHERE account_id=$aid AND folder_name=$source AND unique_id IN ({placeholders}));" +
                $"DELETE FROM AttachmentContent WHERE account_id=$aid AND folder_name=$source AND unique_id IN ({placeholders});" +
                $"DELETE FROM MessageDetail WHERE account_id=$aid AND folder_name=$source AND unique_id IN ({placeholders});" +
                $"DELETE FROM MessageSummary WHERE account_id=$aid AND folder_name=$source AND unique_id IN ({placeholders});";
            command.Parameters.AddWithValue("$aid", accountId.ToString());
            command.Parameters.AddWithValue("$source", folderName);
            for (var i = 0; i < chunk.Count; i++) command.Parameters.AddWithValue($"$u{i}", chunk[i]);
            await command.ExecuteNonQueryAsync(ct);
        }
        await UpdateFolderCountsAsync(conn, tx, accountId, folderName, ct);
        await tx.CommitAsync(ct);
    }

    private static async Task UpdateFolderCountsAsync(SqliteConnection conn, SqliteTransaction tx,
        Guid accountId, string folderName, CancellationToken ct)
    {
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            UPDATE Folder SET
                message_count=(SELECT COUNT(*) FROM MessageSummary
                               WHERE account_id=$aid AND folder_name=$fn),
                unread_count=CASE WHEN kind=$snoozed THEN 0 ELSE
                    (SELECT COUNT(*) FROM MessageSummary
                     WHERE account_id=$aid AND folder_name=$fn AND is_read=0) END
            WHERE account_id=$aid AND full_name=$fn;
            """;
        command.Parameters.AddWithValue("$aid", accountId.ToString());
        command.Parameters.AddWithValue("$fn", folderName);
        command.Parameters.AddWithValue("$snoozed", (int)SpecialFolderKind.Snoozed);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteKeyMutationAsync(SqliteConnection conn, SqliteTransaction tx, string sql,
        Guid accountId, string source, string id, string? destination, CancellationToken ct)
    {
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$aid", accountId.ToString());
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$uid", id);
        if (destination is not null) command.Parameters.AddWithValue("$dest", destination);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task EnsureNotContainerAsync(SqliteConnection conn, SqliteTransaction tx,
        Guid accountId, string folderName, bool allowMissing, CancellationToken ct)
    {
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT is_container FROM Folder WHERE account_id=$aid AND full_name=$fn;";
        command.Parameters.AddWithValue("$aid", accountId.ToString());
        command.Parameters.AddWithValue("$fn", folderName);
        var result = await command.ExecuteScalarAsync(ct);
        if (result is null && !allowMissing) throw new InvalidOperationException("Destination folder does not exist.");
        if (result is not null && Convert.ToInt64(result) != 0)
            throw new InvalidOperationException("A container folder cannot contain messages.");
    }

    // ── Persistent IMAP body-index queue ──────────────────────────────────────

    public async Task<long> CountPendingImapBodiesAsync(IReadOnlyCollection<Guid> accountIds,
        DateTimeOffset retryErrorsBefore, CancellationToken ct = default)
    {
        if (accountIds.Count == 0) return 0;
        await using var conn = await OpenAsync();
        await using var command = conn.CreateCommand();
        var accountSql = AddGuidList(command, "$ba", accountIds);
        command.CommandText = $"""
            SELECT COUNT(*) FROM (
                SELECT s.account_id,
                       CASE WHEN trim(s.internet_message_id, ' <>') <> ''
                            THEN lower(trim(s.internet_message_id, ' <>'))
                            ELSE s.folder_name || char(31) || s.unique_id END AS logical_id
                  FROM MessageSummary s
                  LEFT JOIN MessageDetail d USING(unique_id,account_id,folder_name)
                  LEFT JOIN ImapBodyCacheState q USING(unique_id,account_id,folder_name)
                 WHERE s.account_id IN ({accountSql})
                   AND NOT EXISTS(SELECT 1 FROM SnoozedMessage z WHERE z.account_id=s.account_id
                     AND z.folder_name=s.folder_name AND z.unique_id=s.unique_id)
                   AND (d.unique_id IS NULL OR (d.plain_body='' AND d.html_body=''))
                   AND COALESCE(q.status,0) NOT IN (1,2)
                   AND (COALESCE(q.status,0)<>3 OR q.updated_ticks <= $retry)
                 GROUP BY s.account_id,logical_id
            );
            """;
        command.Parameters.AddWithValue("$retry", retryErrorsBefore.UtcTicks);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    public async Task<IReadOnlyList<ImapBodyDownloadCandidate>> LoadPendingImapBodiesAsync(
        IReadOnlyCollection<Guid> accountIds, int limit, DateTimeOffset retryErrorsBefore,
        CancellationToken ct = default)
    {
        if (accountIds.Count == 0 || limit <= 0) return [];
        await using var conn = await OpenAsync();
        await using var command = conn.CreateCommand();
        var accountSql = AddGuidList(command, "$bl", accountIds);
        command.CommandText = $"""
            WITH candidates AS (
                SELECT s.account_id,s.folder_name,s.unique_id,s.internet_message_id,s.date_ticks,
                       ROW_NUMBER() OVER (
                           PARTITION BY s.account_id,
                               CASE WHEN trim(s.internet_message_id, ' <>') <> ''
                                    THEN lower(trim(s.internet_message_id, ' <>'))
                                    ELSE s.folder_name || char(31) || s.unique_id END
                           ORDER BY CASE WHEN lower(s.folder_name) IN ('in','inbox') THEN 0 ELSE 1 END,
                                    s.date_ticks DESC) AS rn
                  FROM MessageSummary s
                  LEFT JOIN MessageDetail d USING(unique_id,account_id,folder_name)
                  LEFT JOIN ImapBodyCacheState q USING(unique_id,account_id,folder_name)
                 WHERE s.account_id IN ({accountSql})
                   AND NOT EXISTS(SELECT 1 FROM SnoozedMessage z WHERE z.account_id=s.account_id
                     AND z.folder_name=s.folder_name AND z.unique_id=s.unique_id)
                   AND (d.unique_id IS NULL OR (d.plain_body='' AND d.html_body=''))
                   AND COALESCE(q.status,0) NOT IN (1,2)
                   AND (COALESCE(q.status,0)<>3 OR q.updated_ticks <= $retry)
            )
            SELECT account_id,folder_name,unique_id,internet_message_id
              FROM candidates WHERE rn=1
             ORDER BY date_ticks DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$retry", retryErrorsBefore.UtcTicks);
        command.Parameters.AddWithValue("$limit", limit);
        var result = new List<ImapBodyDownloadCandidate>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new ImapBodyDownloadCandidate(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                reader.GetString(2), reader.IsDBNull(3) ? string.Empty : reader.GetString(3)));
        return result;
    }

    public async Task<MailMessageDetail?> LoadCachedImapBodyByInternetMessageIdAsync(Guid accountId,
        string internetMessageId, CancellationToken ct = default)
    {
        var normalized = NormalizeInternetMessageId(internetMessageId);
        if (normalized.Length == 0) return null;
        await using var conn = await OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT s.folder_name,s.unique_id
              FROM MessageSummary s
              JOIN MessageDetail d USING(unique_id,account_id,folder_name)
              LEFT JOIN ImapBodyCacheState q USING(unique_id,account_id,folder_name)
             WHERE s.account_id=$aid
               AND lower(trim(s.internet_message_id, ' <>'))=$imid
               AND ((d.plain_body<>'' OR d.html_body<>'') OR q.status=2)
             LIMIT 1;
            """;
        command.Parameters.AddWithValue("$aid", accountId.ToString());
        command.Parameters.AddWithValue("$imid", normalized);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var folder = reader.GetString(0);
        var uid = reader.GetString(1);
        await reader.DisposeAsync();
        return await LoadDetailAsync(accountId, folder, uid);
    }

    public Task MarkImapBodyDownloadStartedAsync(ImapBodyDownloadCandidate candidate,
        CancellationToken ct = default) => SetImapBodyStateAsync(candidate, ImapBodyCacheStatus.Pending, string.Empty, ct);

    public Task MarkImapBodyDownloadErrorAsync(ImapBodyDownloadCandidate candidate, string failureMessage,
        CancellationToken ct = default) => SetImapBodyStateAsync(candidate, ImapBodyCacheStatus.Error, failureMessage, ct);

    public async Task<int> SaveImapBodyAndCopiesAsync(ImapBodyDownloadCandidate candidate,
        MailMessageDetail detail, ImapBodyCacheStatus status, CancellationToken ct = default)
    {
        var copies = new List<(string Folder, string Uid)>();
        await using (var conn = await OpenAsync())
        await using (var command = conn.CreateCommand())
        {
            var normalized = NormalizeInternetMessageId(candidate.InternetMessageId);
            command.CommandText = normalized.Length == 0
                ? "SELECT folder_name,unique_id FROM MessageSummary WHERE account_id=$aid AND folder_name=$fn AND unique_id=$uid;"
                : "SELECT folder_name,unique_id FROM MessageSummary WHERE account_id=$aid AND lower(trim(internet_message_id, ' <>'))=$imid;";
            command.Parameters.AddWithValue("$aid", candidate.AccountId.ToString());
            command.Parameters.AddWithValue("$fn", candidate.FolderName);
            command.Parameters.AddWithValue("$uid", candidate.MessageId);
            command.Parameters.AddWithValue("$imid", normalized);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) copies.Add((reader.GetString(0), reader.GetString(1)));
        }

        if (copies.Count == 0) copies.Add((candidate.FolderName, candidate.MessageId));
        foreach (var copy in copies)
        {
            ct.ThrowIfCancellationRequested();
            await UpsertDetailAsync(CloneImapDetail(detail, candidate.AccountId, copy.Folder, copy.Uid));
        }
        await SetImapBodyStateAsync(candidate, status, string.Empty, ct);
        return copies.Count;
    }

    private async Task SetImapBodyStateAsync(ImapBodyDownloadCandidate candidate,
        ImapBodyCacheStatus status, string error, CancellationToken ct)
    {
        await using var conn = await OpenAsync();
        await using var command = conn.CreateCommand();
        var normalized = NormalizeInternetMessageId(candidate.InternetMessageId);
        command.CommandText = normalized.Length == 0 ? """
            INSERT INTO ImapBodyCacheState(unique_id,account_id,folder_name,status,attempt_count,last_error,updated_ticks)
            VALUES($uid,$aid,$fn,$status,$attempt,$error,$ticks)
            ON CONFLICT(unique_id,account_id,folder_name) DO UPDATE SET
                status=excluded.status,attempt_count=ImapBodyCacheState.attempt_count+excluded.attempt_count,
                last_error=excluded.last_error,updated_ticks=excluded.updated_ticks;
            """ : """
            INSERT INTO ImapBodyCacheState(unique_id,account_id,folder_name,status,attempt_count,last_error,updated_ticks)
            SELECT unique_id,account_id,folder_name,$status,$attempt,$error,$ticks
              FROM MessageSummary
             WHERE account_id=$aid AND lower(trim(internet_message_id, ' <>'))=$imid
            ON CONFLICT(unique_id,account_id,folder_name) DO UPDATE SET
                status=excluded.status,attempt_count=ImapBodyCacheState.attempt_count+excluded.attempt_count,
                last_error=excluded.last_error,updated_ticks=excluded.updated_ticks;
            """;
        command.Parameters.AddWithValue("$uid", candidate.MessageId);
        command.Parameters.AddWithValue("$aid", candidate.AccountId.ToString());
        command.Parameters.AddWithValue("$fn", candidate.FolderName);
        command.Parameters.AddWithValue("$imid", normalized);
        command.Parameters.AddWithValue("$status", (int)status);
        command.Parameters.AddWithValue("$attempt", status == ImapBodyCacheStatus.Pending ? 1 : 0);
        command.Parameters.AddWithValue("$error", error.Length > 1000 ? error[..1000] : error);
        command.Parameters.AddWithValue("$ticks", DateTimeOffset.UtcNow.UtcTicks);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static string AddGuidList(SqliteCommand command, string prefix, IReadOnlyCollection<Guid> ids)
    {
        var names = new List<string>(ids.Count);
        var index = 0;
        foreach (var id in ids)
        {
            var name = $"{prefix}{index++}";
            names.Add(name);
            command.Parameters.AddWithValue(name, id.ToString());
        }
        return string.Join(',', names);
    }

    private static string NormalizeInternetMessageId(string? value) =>
        (value ?? string.Empty).Trim().Trim('<', '>').ToLowerInvariant();

    private static MailMessageDetail CloneImapDetail(MailMessageDetail source, Guid accountId,
        string folderName, string messageId) => new()
    {
        MessageId = messageId, AccountId = accountId, FolderName = folderName,
        To = source.To, Cc = source.Cc, Bcc = source.Bcc, ReplyTo = source.ReplyTo,
        PlainTextBody = source.PlainTextBody, HtmlBody = source.HtmlBody,
        RawHeaders = source.RawHeaders, Attachments = source.Attachments.ToList(),
        CalendarIcs = source.CalendarIcs, CalendarInvite = source.CalendarInvite,
        DraftComposeMode = source.DraftComposeMode, DraftSpellLanguage = source.DraftSpellLanguage,
        InternetMessageId = source.InternetMessageId,
    };
}
