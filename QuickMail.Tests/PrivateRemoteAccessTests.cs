using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.IO;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using QuickMail.Models;
using QuickMail.Services;

namespace QuickMail.Tests;

public class PrivateRemoteAccessTests
{
    [Fact]
    public void TailscaleSetup_DetectsDedicatedPortWithoutClaimingAnotherService()
    {
        const string config = """
            {"Web":{"machine.example.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:9000"}}},
            "machine.example.ts.net:8443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:48937"}}}}}
            """;
        Assert.Contains("127.0.0.1:48937", TailscaleRemoteSetupService.GetPortConfig(config, 8443)!);
        Assert.DoesNotContain("127.0.0.1:48937",
            TailscaleRemoteSetupService.GetPortConfig(config, 443)!);
        Assert.Null(TailscaleRemoteSetupService.GetPortConfig(config, 9443));
        Assert.True(TailscaleRemoteSetupService.FunnelEnabled(
            "{\"AllowFunnel\":{\"machine.example.ts.net:8443\":true}}", 8443));
        Assert.False(TailscaleRemoteSetupService.FunnelEnabled(
            "{\"AllowFunnel\":{\"machine.example.ts.net:8443\":false}}", 8443));
        Assert.True(TailscaleRemoteSetupService.TryGetServeConsentUrl(
            " https://login.tailscale.com/f/serve?node=example ", out var consent));
        Assert.Equal("https://login.tailscale.com/f/serve?node=example", consent);
        Assert.False(TailscaleRemoteSetupService.TryGetServeConsentUrl(
            "https://login.tailscale.com.evil.example/f/serve?node=example", out _));
    }

    private sealed class MemoryCredentials : ICredentialService
    {
        private readonly Dictionary<string, string> _secrets = new();
        public void SavePassword(Guid accountId, string password) { }
        public string? GetPassword(Guid accountId) => null;
        public void DeletePassword(Guid accountId) { }
        public void SaveSecret(string key, string value) => _secrets[key] = value;
        public string? GetSecret(string key) => _secrets.GetValueOrDefault(key);
        public void DeleteSecret(string key) => _secrets.Remove(key);
    }

    private sealed class MemoryQueue : IOutgoingMailQueue
    {
        public ComposeModel? LastMessage { get; private set; }
        public Task<Guid> QueueImmediateAsync(ComposeModel message, Guid? replaceScheduledId = null,
            DateTimeOffset? notBeforeUtc = null, CancellationToken ct = default)
        {
            LastMessage = message;
            return Task.FromResult(Guid.NewGuid());
        }
        public Task<Guid> ScheduleAsync(ComposeModel message, DateTimeOffset sendAtUtc,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReplaceAsync(Guid id, ComposeModel message, DateTimeOffset sendAtUtc,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ComposeModel?> UndoSendAsync(Guid id, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class NonPumpingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) { }
    }

    [Fact]
    public async Task LoopbackCompanion_ClosesWithoutPumpingTheUiThread()
    {
        var profileDir = Path.Combine(Path.GetTempPath(), "QuickMailRemoteShutdown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profileDir);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var profile = new ProfileContext(profileDir);
        var service = new PrivateRemoteAccessService(profile, new MemoryCredentials(),
            null!, null!, null!, null!, null!, null!, port);
        try
        {
            await service.StartAsync();
            Exception? shutdownError = null;
            var shutdownThread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new NonPumpingContext());
                try { service.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                catch (Exception ex) { shutdownError = ex; }
            }) { IsBackground = true };
            shutdownThread.Start();
            Assert.True(shutdownThread.Join(TimeSpan.FromSeconds(10)),
                "Remote server shutdown must not wait for the blocked UI synchronization context.");
            Assert.Null(shutdownError);
        }
        finally
        {
            await service.DisposeAsync();
            Directory.Delete(profileDir, recursive: true);
        }
    }

    [Fact]
    public async Task LoopbackCompanion_RequiresCodeAndInvalidatesSessionWhenStopped()
    {
        var profileDir = Path.Combine(Path.GetTempPath(), "QuickMailRemoteTest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profileDir);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var profile = new ProfileContext(profileDir);
        using var activity = new MailActivityPolicyService(profile);
        var credentials = new MemoryCredentials();
        var accounts = new AccountService(profile);
        var sendingAccount = new AccountModel { Username = "sender@example.com", BackendKind = BackendKind.LocalArchive };
        var otherAccount = new AccountModel { Username = "other@example.com" };
        accounts.SaveAccounts([sendingAccount, otherAccount]);
        var queue = new MemoryQueue();
        var store = new LocalStoreService(profile);
        store.Initialize();
        await store.SaveFoldersAsync(sendingAccount.Id,
        [
            new MailFolderModel { AccountId = sendingAccount.Id, FullName = "INBOX", DisplayName = "In", Kind = SpecialFolderKind.Inbox },
            new MailFolderModel { AccountId = sendingAccount.Id, FullName = "Dinamica/Proveedores", DisplayName = "Proveedores" },
            new MailFolderModel { AccountId = sendingAccount.Id, FullName = "Scheduled", DisplayName = "Scheduled", Kind = SpecialFolderKind.Scheduled }
        ]);
        await store.SaveFoldersAsync(otherAccount.Id,
        [
            new MailFolderModel { AccountId = otherAccount.Id, FullName = "INBOX", DisplayName = "In", Kind = SpecialFolderKind.Inbox }
        ]);
        await store.UpsertSummariesAsync(
        [
            new MailMessageSummary { AccountId = sendingAccount.Id, FolderName = "INBOX", MessageId = "in-1",
                InternetMessageId = "<invoice-123@example.com>",
                From = "Someone <one@example.com>", Subject = "Welcome", Date = DateTimeOffset.UtcNow.AddMinutes(-1) },
            new MailMessageSummary { AccountId = sendingAccount.Id, FolderName = "Dinamica/Proveedores", MessageId = "filed-1",
                From = "Vendor <vendor@example.com>", Subject = "Unique invoice term", Date = DateTimeOffset.UtcNow },
            new MailMessageSummary { AccountId = otherAccount.Id, FolderName = "INBOX", MessageId = "other-1",
                From = "Another <another@example.com>", Subject = "Unrelated", Date = DateTimeOffset.UtcNow.AddMinutes(-2) },
            new MailMessageSummary { AccountId = sendingAccount.Id, FolderName = "Scheduled", MessageId = "future-1",
                From = "Me <sender@example.com>", Subject = "Future reminder", Date = DateTimeOffset.UtcNow.AddDays(30) }
        ]);
        var attachmentPath = Path.Combine(profileDir, "invoice.pdf");
        var attachmentBytes = new byte[] { 37, 80, 68, 70, 45, 49, 46, 52 };
        await File.WriteAllBytesAsync(attachmentPath, attachmentBytes);
        await store.UpsertDetailAsync(new MailMessageDetail
        {
            AccountId = sendingAccount.Id, FolderName = "INBOX", MessageId = "in-1",
            InternetMessageId = "<invoice-123@example.com>", From = "Someone <one@example.com>",
            Subject = "Welcome", PlainTextBody = "Hello",
            Attachments = [new AttachmentModel { FileName = "invoice.pdf", PartSpecifier = attachmentPath,
                FileSize = attachmentBytes.Length, ContentType = "application/pdf" }]
        });
        var attachmentInfo = new FileInfo(attachmentPath);
        var attachmentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(attachmentBytes));
        await store.SaveAttachmentHashAsync(attachmentPath, attachmentInfo.Length,
            attachmentInfo.LastWriteTimeUtc.Ticks, attachmentHash);
        await store.ReplaceAttachmentIndexAsync(new AttachmentIndexCandidate(sendingAccount.Id,
            "in-1", "INBOX", "invoice.pdf", attachmentPath, attachmentBytes.Length), attachmentHash,
            [new ExtractedAttachmentText("", "indexed", "Special invoice token zephyrledger")]);
        await using var service = new PrivateRemoteAccessService(profile, credentials,
            accounts, store, new LocalMailService(store), queue,
            activity, new ConfigService(profile), port);
        var remoteReads = new List<(Guid AccountId, string Folder, string Id)>();
        service.MessageRead += (accountId, folder, id) => remoteReads.Add((accountId, folder, id));
        try
        {
            Assert.False(service.IsConfiguredEnabled);
            await service.StartAsync();
            Assert.True(service.IsRunning);
            using (var unauthenticatedMcp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") })
                Assert.Equal(HttpStatusCode.Unauthorized,
                    (await unauthenticatedMcp.PostAsync("mcp", JsonContent.Create(new { }))).StatusCode);
            var mcpToken = service.GetMcpReadToken();
            Assert.NotEqual(service.GetAccessCode(), mcpToken);
            using (var webCodeRequest = new HttpRequestMessage(HttpMethod.Post,
                $"http://127.0.0.1:{port}/mcp") { Content = JsonContent.Create(new { }) })
            using (var authClient = new HttpClient())
            {
                webCodeRequest.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", service.GetAccessCode());
                Assert.Equal(HttpStatusCode.Unauthorized,
                    (await authClient.SendAsync(webCodeRequest)).StatusCode);
                using var browserRequest = new HttpRequestMessage(HttpMethod.Post,
                    $"http://127.0.0.1:{port}/mcp") { Content = JsonContent.Create(new { }) };
                browserRequest.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", mcpToken);
                browserRequest.Headers.Add("Origin", "https://untrusted.example");
                Assert.Equal(HttpStatusCode.Unauthorized,
                    (await authClient.SendAsync(browserRequest)).StatusCode);
            }
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri($"http://127.0.0.1:{port}/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + mcpToken
                }
            });
            await using (var mcp = await McpClient.CreateAsync(transport))
            {
                var toolNames = (await mcp.ListToolsAsync()).Select(tool => tool.Name).ToArray();
                Assert.Contains("search_messages", toolNames);
                Assert.Contains("get_message", toolNames);
                Assert.DoesNotContain("send_message", toolNames);
                var firstPage = await mcp.CallToolAsync("search_messages",
                    new Dictionary<string, object?> { ["limit"] = 1 });
                using var firstJson = JsonDocument.Parse(Assert.Single(firstPage.Content.OfType<TextContentBlock>()).Text);
                Assert.True(firstJson.RootElement.GetProperty("hasMore").GetBoolean());
                Assert.Equal(1, firstJson.RootElement.GetProperty("messages").GetArrayLength());
                Assert.False(firstJson.RootElement.TryGetProperty("total", out _));
                var secondPage = await mcp.CallToolAsync("search_messages",
                    new Dictionary<string, object?> { ["limit"] = 1, ["offset"] = 1 });
                using var secondJson = JsonDocument.Parse(Assert.Single(secondPage.Content.OfType<TextContentBlock>()).Text);
                Assert.Equal("in-1", secondJson.RootElement.GetProperty("messages")[0].GetProperty("id").GetString());
                Assert.Equal("<invoice-123@example.com>", secondJson.RootElement.GetProperty("messages")[0]
                    .GetProperty("messageId").GetString());
                var attachmentRow = secondJson.RootElement.GetProperty("messages")[0]
                    .GetProperty("attachments")[0];
                Assert.Equal("invoice.pdf", attachmentRow.GetProperty("name").GetString());
                Assert.Equal(attachmentHash, attachmentRow.GetProperty("sha256").GetString());
                Assert.Equal(0, attachmentRow.GetProperty("attachmentId").GetInt32());
                var searched = await mcp.CallToolAsync("search_messages",
                    new Dictionary<string, object?> { ["query"] = "invoice" });
                using var searchedJson = JsonDocument.Parse(Assert.Single(searched.Content.OfType<TextContentBlock>()).Text);
                Assert.Equal("filed-1", searchedJson.RootElement.GetProperty("messages")[0].GetProperty("id").GetString());
                Assert.False(searchedJson.RootElement.GetProperty("hasMore").GetBoolean());
                var indexedSearch = await mcp.CallToolAsync("search_messages",
                    new Dictionary<string, object?> { ["query"] = "zephyrledger" });
                using var indexedJson = JsonDocument.Parse(Assert.Single(indexedSearch.Content.OfType<TextContentBlock>()).Text);
                Assert.Equal("in-1", indexedJson.RootElement.GetProperty("messages")[0].GetProperty("id").GetString());
                var filtered = await mcp.CallToolAsync("search_messages", new Dictionary<string, object?>
                {
                    ["accountId"] = sendingAccount.Id.ToString(), ["folder"] = "INBOX",
                    ["hasAttachments"] = true, ["attachmentExtension"] = "pdf",
                    ["dateFrom"] = DateTime.Now.AddDays(-1).ToString("yyyy-MM-dd"),
                    ["dateTo"] = DateTime.Now.AddDays(1).ToString("yyyy-MM-dd")
                });
                using var filteredJson = JsonDocument.Parse(Assert.Single(filtered.Content.OfType<TextContentBlock>()).Text);
                Assert.Single(filteredJson.RootElement.GetProperty("messages").EnumerateArray());
                Assert.Equal("in-1", filteredJson.RootElement.GetProperty("messages")[0].GetProperty("id").GetString());
                var badFilter = await mcp.CallToolAsync("search_messages",
                    new Dictionary<string, object?> { ["dateFrom"] = "last Tuesday" });
                Assert.True(badFilter.IsError);
                var badLimit = await mcp.CallToolAsync("search_messages",
                    new Dictionary<string, object?> { ["limit"] = 101 });
                Assert.True(badLimit.IsError);
                Assert.Contains("limit must be between 1 and 100",
                    Assert.Single(badLimit.Content.OfType<TextContentBlock>()).Text);
                var attachmentResult = await mcp.CallToolAsync("get_attachment", new Dictionary<string, object?>
                {
                    ["accountId"] = sendingAccount.Id.ToString(), ["folder"] = "INBOX",
                    ["id"] = "in-1", ["attachmentId"] = 0
                });
                using var attachmentJson = JsonDocument.Parse(Assert.Single(attachmentResult.Content.OfType<TextContentBlock>()).Text);
                Assert.Equal(attachmentHash, attachmentJson.RootElement.GetProperty("sha256").GetString());
                Assert.Equal(Convert.ToBase64String(attachmentBytes), attachmentJson.RootElement.GetProperty("contentBase64").GetString());
                var invalidAttachment = await mcp.CallToolAsync("get_attachment", new Dictionary<string, object?>
                {
                    ["accountId"] = sendingAccount.Id.ToString(), ["folder"] = "INBOX",
                    ["id"] = "in-1", ["attachmentId"] = 99
                });
                Assert.True(invalidAttachment.IsError);
                var extracted = await mcp.CallToolAsync("get_attachment_text", new Dictionary<string, object?>
                {
                    ["accountId"] = sendingAccount.Id.ToString(), ["folder"] = "INBOX",
                    ["id"] = "in-1", ["attachmentId"] = 0
                });
                using var extractedJson = JsonDocument.Parse(Assert.Single(extracted.Content.OfType<TextContentBlock>()).Text);
                Assert.Contains("zephyrledger", extractedJson.RootElement.GetProperty("entries")[0]
                    .GetProperty("text").GetString());
                var message = await mcp.CallToolAsync("get_message", new Dictionary<string, object?>
                {
                    ["accountId"] = sendingAccount.Id.ToString(), ["folder"] = "INBOX", ["id"] = "in-1"
                });
                using var messageJson = JsonDocument.Parse(Assert.Single(message.Content.OfType<TextContentBlock>()).Text);
                Assert.Equal("Hello", messageJson.RootElement.GetProperty("body").GetString());
                Assert.False((await store.LoadDetailAsync(sendingAccount.Id, "INBOX", "in-1"))!.IsRead);
                Assert.Empty(remoteReads);
            }
            var replacementMcpToken = service.RotateMcpReadToken();
            Assert.NotEqual(mcpToken, replacementMcpToken);
            using (var oldTokenClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") })
            {
                oldTokenClient.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", mcpToken);
                Assert.Equal(HttpStatusCode.Unauthorized,
                    (await oldTokenClient.PostAsync("mcp", JsonContent.Create(new { }))).StatusCode);
                oldTokenClient.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", replacementMcpToken);
                Assert.NotEqual(HttpStatusCode.Unauthorized,
                    (await oldTokenClient.PostAsync("mcp", JsonContent.Create(new { }))).StatusCode);
            }
            var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
            using var client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("api/accounts")).StatusCode);
            using var bad = new HttpRequestMessage(HttpMethod.Post, "api/login")
                { Content = JsonContent.Create(new { code = "incorrect" }) };
            bad.Headers.Add("X-QuickMail-Request", "1");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(bad)).StatusCode);
            using var good = new HttpRequestMessage(HttpMethod.Post, "api/login")
                { Content = JsonContent.Create(new { code = service.GetAccessCode() }) };
            good.Headers.Add("X-QuickMail-Request", "1");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(good)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("api/accounts")).StatusCode);
            var tabs = await client.GetFromJsonAsync<FolderTab[]>("api/folder-tabs");
            Assert.Contains(tabs!, tab => tab.Id == "in");
            Assert.Contains(tabs!, tab => tab.Id == "folder:Proveedores" && tab.Label == "Proveedores");
            var all = await client.GetFromJsonAsync<MessagePage>("api/messages?limit=1");
            Assert.Equal(3, all!.Total);
            Assert.True(all.HasMore);
            Assert.Equal("Proveedores", all.Messages[0].FolderLabel);
            var next = await client.GetFromJsonAsync<MessagePage>("api/messages?limit=1&offset=1");
            Assert.Equal("INBOX", next!.Messages[0].Folder);
            Assert.Equal("In", next.Messages[0].FolderLabel);
            Assert.DoesNotContain(all.Messages, message => message.Id == "future-1");
            Assert.Empty((await client.GetFromJsonAsync<MessagePage>("api/messages?q=Future%20reminder"))!.Messages);
            using var anonymousClient = new HttpClient { BaseAddress = client.BaseAddress };
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymousClient
                .GetAsync($"api/attachment?accountId={sendingAccount.Id}&folder=INBOX&id=in-1&index=0")).StatusCode);
            var attachment = await client.GetAsync(
                $"api/attachment?accountId={sendingAccount.Id}&folder=INBOX&id=in-1&index=0");
            Assert.Equal(HttpStatusCode.OK, attachment.StatusCode);
            Assert.Equal(attachmentBytes, await attachment.Content.ReadAsByteArrayAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(
                $"api/attachment?accountId={sendingAccount.Id}&folder=INBOX&id=in-1&index=1")).StatusCode);
            Assert.False((await store.LoadDetailAsync(sendingAccount.Id, "INBOX", "in-1"))!.IsRead);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(
                $"api/message?accountId={sendingAccount.Id}&folder=INBOX&id=in-1")).StatusCode);
            Assert.True((await store.LoadDetailAsync(sendingAccount.Id, "INBOX", "in-1"))!.IsRead);
            Assert.Equal((sendingAccount.Id, "INBOX", "in-1"), Assert.Single(remoteReads));
            var found = await client.GetFromJsonAsync<MessagePage>("api/messages?q=invoice");
            Assert.Single(found!.Messages);
            Assert.Equal("Dinamica/Proveedores", found.Messages[0].Folder);
            var filed = await client.GetFromJsonAsync<MessagePage>("api/messages?view=folder%3AProveedores");
            Assert.Equal(1, filed!.Total);
            Assert.Equal("filed-1", filed.Messages[0].Id);
            var inbox = await client.GetFromJsonAsync<MessagePage>("api/messages?view=in");
            Assert.Equal(2, inbox!.Total);
            Assert.Empty((await client.GetFromJsonAsync<MessagePage>("api/messages?view=in&q=invoice"))!.Messages);
            var accountOnly = await client.GetFromJsonAsync<MessagePage>(
                $"api/messages?accountId={otherAccount.Id}");
            Assert.Equal(1, accountOnly!.Total);
            Assert.Equal("other-1", accountOnly.Messages[0].Id);
            var scopedSearch = await client.GetFromJsonAsync<MessagePage>(
                $"api/messages?accountId={otherAccount.Id}&q=invoice");
            Assert.Empty(scopedSearch!.Messages);
            var scopedTabs = await client.GetFromJsonAsync<FolderTab[]>(
                $"api/folder-tabs?accountId={otherAccount.Id}");
            Assert.DoesNotContain(scopedTabs!, tab => tab.Id == "folder:Proveedores");
            using var preflight = new HttpRequestMessage(HttpMethod.Options, "api/token-login");
            preflight.Headers.Host = "eqm.example.ts.net";
            preflight.Headers.Add("Origin", "https://dinamicatech.github.io");
            preflight.Headers.Add("Access-Control-Request-Method", "POST");
            preflight.Headers.Add("Access-Control-Request-Headers", "content-type,x-quickmail-request");
            var preflightResponse = await client.SendAsync(preflight);
            Assert.Equal(HttpStatusCode.NoContent, preflightResponse.StatusCode);
            Assert.Equal("https://dinamicatech.github.io",
                preflightResponse.Headers.GetValues("Access-Control-Allow-Origin").Single());
            using var pagesLogin = new HttpRequestMessage(HttpMethod.Post, "api/token-login")
                { Content = JsonContent.Create(new { code = service.GetAccessCode() }) };
            pagesLogin.Headers.Host = "eqm.example.ts.net";
            pagesLogin.Headers.Add("Origin", "https://dinamicatech.github.io");
            pagesLogin.Headers.Add("X-QuickMail-Request", "1");
            var tokenResponse = await client.SendAsync(pagesLogin);
            Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
            var token = (await tokenResponse.Content.ReadFromJsonAsync<TokenResult>())!.Token;
            using var pagesAccounts = new HttpRequestMessage(HttpMethod.Get, "api/accounts");
            pagesAccounts.Headers.Host = "eqm.example.ts.net";
            pagesAccounts.Headers.Add("Origin", "https://dinamicatech.github.io");
            pagesAccounts.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(pagesAccounts)).StatusCode);
            using var send = new HttpRequestMessage(HttpMethod.Post, "api/send")
            {
                Content = JsonContent.Create(new
                {
                    accountId = sendingAccount.Id, kind = "new", to = "recipient@example.com",
                    subject = "Private test", body = "Line one\nLine two"
                })
            };
            send.Headers.Add("X-QuickMail-Request", "1");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(send)).StatusCode);
            Assert.Equal("Line one\nLine two", queue.LastMessage?.Body);
            using var foreignHost = new HttpRequestMessage(HttpMethod.Get, "api/session");
            foreignHost.Headers.Host = "example.com";
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreignHost)).StatusCode);
            await service.StopAsync();
            Assert.False(service.IsRunning);
            Assert.False(service.IsConfiguredEnabled);
        }
        finally
        {
            // The path was created uniquely by this test; no user profile is touched.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(profileDir, recursive: true);
        }
    }

    private sealed record TokenResult(string Token);
    private sealed record FolderTab(string Id, string Label, long Unread);
    private sealed record MessagePage(bool HasMore, long Total, MessageRow[] Messages);
    private sealed record MessageRow(string Id, string Folder, string FolderLabel);
}
