using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using QuickMail.Models;
using QuickMail.Services;

namespace QuickMail.Tests;

public class McpAttachmentIndexRegressionTests
{
    [Fact]
    public async Task ExistingIndexDoesNotHideNewManagedAttachmentsAndMcpHashesTheirPage()
    {
        var directory = Path.Combine(Path.GetTempPath(), "QuickMail-mcp-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var profile = new ProfileContext(directory);
            var store = new LocalStoreService(profile);
            store.Initialize();
            var account = Guid.NewGuid();
            var attachmentsDir = Path.Combine(directory, "Attachments", "Received");
            Directory.CreateDirectory(attachmentsDir);
            var oldPath = Path.Combine(attachmentsDir, "old.txt");
            var newPath = Path.Combine(attachmentsDir, "new.txt");
            await File.WriteAllTextAsync(oldPath, "Old indexed attachment");
            await File.WriteAllTextAsync(newPath, "New invoice search token");
            foreach (var (id, path) in new[] { ("old", oldPath), ("new", newPath) })
            {
                var message = new MailMessageDetail
                {
                    AccountId = account, FolderName = "INBOX", MessageId = id,
                    From = "sender@example.com", Subject = id, Date = DateTimeOffset.UtcNow,
                    Attachments = [new AttachmentModel { FileName = Path.GetFileName(path),
                        PartSpecifier = path, FileSize = new FileInfo(path).Length, ContentType = "text/plain" }]
                };
                await store.SaveLocalMessageAsync(message);
            }
            await store.ReplaceAttachmentIndexAsync(
                new AttachmentIndexCandidate(account, "old", "INBOX", "old.txt", oldPath, new FileInfo(oldPath).Length),
                "old", [new ExtractedAttachmentText("", "indexed", "Old indexed attachment")]);

            Assert.False(await store.NeedsInitialAttachmentIndexAsync());
            Assert.True(await store.HasUnindexedAttachmentsAsync());

            var summary = new MailMessageSummary { AccountId = account, FolderName = "INBOX", MessageId = "new" };
            var before = await store.LoadMcpAttachmentsAsync([summary]);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("New invoice search token"))),
                Assert.Single(before).Sha256);

            await new AttachmentIndexingService(store, new ConfigService(profile)).IndexAllAsync();
            Assert.False(await store.HasUnindexedAttachmentsAsync());
            var text = await store.LoadMcpAttachmentTextAsync(account, "INBOX", "new", "new.txt", newPath);
            Assert.Contains("New invoice search token", Assert.Single(text).Text);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }
}
