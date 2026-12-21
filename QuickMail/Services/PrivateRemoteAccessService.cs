using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using MimeKit;
using QuickMail.Helpers;
using QuickMail.Models;
using QuickMail.ViewModels;

namespace QuickMail.Services;

/// <summary>
/// Optional loopback-only web companion. Tailscale Serve may proxy it inside a private tailnet;
/// QuickMail never binds a public interface or gives the web client direct database/SMTP access.
/// </summary>
public sealed class PrivateRemoteAccessService : IAsyncDisposable
{
    public const int Port = 48937;
    public const string LocalUrl = "http://127.0.0.1:48937/";
    private const string CookieName = "qm_remote_session";
    private const string PagesOrigin = "https://dinamicatech.github.io";
    private readonly ProfileContext _profile;
    private readonly ICredentialService _credentials;
    private readonly IAccountService _accounts;
    private readonly ILocalStoreService _store;
    private readonly IMailService _mail;
    private readonly IOutgoingMailQueue _queue;
    private readonly MailActivityPolicyService _activity;
    private readonly IConfigService _config;
    private readonly string _settingsPath;
    private readonly string _credentialKey;
    private readonly string _mcpCredentialKey;
    private readonly int _port;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _loginGate = new();
    private readonly Queue<DateTimeOffset> _failedLogins = new();
    private WebApplication? _host;
    private bool _disposed;

    /// <summary>Raised after a remote reader has persisted an unread message as read.</summary>
    public event Action<Guid, string, string>? MessageRead;

    private sealed record Settings(bool Enabled);
    private sealed record LoginRequest(string Code);
    private sealed record SendRequest(Guid AccountId, string Kind, string To, string? Cc,
        string? Bcc, string? Subject, string? Body, Guid? SourceAccountId,
        string? SourceFolder, string? SourceMessageId);

    public PrivateRemoteAccessService(ProfileContext profile, ICredentialService credentials,
        IAccountService accounts, ILocalStoreService store, IMailService mail,
        IOutgoingMailQueue queue, MailActivityPolicyService activity, IConfigService config,
        int port = Port)
    {
        _profile = profile;
        _credentials = credentials;
        _accounts = accounts;
        _store = store;
        _mail = mail;
        _queue = queue;
        _activity = activity;
        _config = config;
        _port = port;
        _settingsPath = Path.Combine(profile.ProfileDir, "private-remote-access.json");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(profile.ProfileDir).ToUpperInvariant()));
        _credentialKey = "QuickMail:PrivateRemote:" + Convert.ToHexString(hash.AsSpan(0, 12));
        _mcpCredentialKey = "QuickMail:PrivateRemoteMcp:" + Convert.ToHexString(hash.AsSpan(0, 12));
    }

    public bool IsRunning => _host != null;
    public bool IsConfiguredEnabled
    {
        get
        {
            try { return File.Exists(_settingsPath) &&
                JsonSerializer.Deserialize<Settings>(File.ReadAllText(_settingsPath))?.Enabled == true; }
            catch (Exception ex) { LogService.Log("Read private remote access settings", ex); return false; }
        }
    }

    /// <summary>Only displayed on the local desktop when the operator explicitly requests it.</summary>
    public string GetAccessCode()
    {
        var code = _credentials.GetSecret(_credentialKey);
        if (!string.IsNullOrWhiteSpace(code)) return code;
        code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _credentials.SaveSecret(_credentialKey, code);
        return code;
    }

    /// <summary>A separate, revocable read-only credential for MCP clients.</summary>
    public string GetMcpReadToken()
    {
        var token = _credentials.GetSecret(_mcpCredentialKey);
        if (!string.IsNullOrWhiteSpace(token)) return token;
        return RotateMcpReadToken();
    }

    public string RotateMcpReadToken()
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _credentials.SaveSecret(_mcpCredentialKey, token);
        return token;
    }

    public async Task StartIfEnabledAsync()
    {
        if (IsConfiguredEnabled) await StartAsync().ConfigureAwait(false);
    }

    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_host != null) return;
            _ = GetAccessCode(); // Fail closed if secure credential storage is unavailable.
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(PrivateRemoteAccessService).Assembly.FullName,
                EnvironmentName = Environments.Production
            });
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.ListenLocalhost(_port);
                options.Limits.MaxRequestBodySize = 512 * 1024;
            });
            builder.Services.AddSingleton(this);
            builder.Services.AddMcpServer()
                .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
                .WithTools<PrivateRemoteMcpTools>();
            var host = builder.Build();
            Configure(host);
            try { await host.StartAsync().ConfigureAwait(false); }
            catch { await host.DisposeAsync().ConfigureAwait(false); throw; }
            try { AtomicJsonFile.Write(_settingsPath, new Settings(true)); }
            catch
            {
                await host.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                await host.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            _host = host;
            LogService.Log($"Private remote access listening on loopback port {_port}.");
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            AtomicJsonFile.Write(_settingsPath, new Settings(false));
            var host = _host;
            _host = null;
            _sessions.Clear();
            if (host != null)
            {
                await host.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                await host.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally { _lifecycle.Release(); }
    }

    private void Configure(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            // Tailscale Serve forwards to loopback. Reject DNS rebinding and public hostnames.
            var host = context.Request.Host.Host;
            if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                host != "127.0.0.1" && host != "[::1]" &&
                !host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                // Native MCP clients use a dedicated bearer credential, never the web cookie
                // or access code. Browser origins are rejected to avoid cross-site requests.
                if (!string.IsNullOrEmpty(context.Request.Headers.Origin) ||
                    !IsMcpAuthenticated(context))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentSecurityPolicy =
                "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
                "connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.XFrameOptions = "DENY";
            if (IsPagesOrigin(context))
            {
                context.Response.Headers.AccessControlAllowOrigin = PagesOrigin;
                context.Response.Headers.Vary = "Origin";
                context.Response.Headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                context.Response.Headers.AccessControlAllowHeaders =
                    "Authorization, Content-Type, X-QuickMail-Request";
                context.Response.Headers.AccessControlMaxAge = "600";
            }
            if (context.Request.Method == "OPTIONS")
            {
                context.Response.StatusCode = IsPagesOrigin(context) ? 204 : 403;
                return;
            }
            await next();
        });

        app.MapGet("/", () => Results.Content(ReadAsset("index.html"), "text/html; charset=utf-8"));
        app.MapMcp("/mcp");
        app.MapGet("/app.js", () => Results.Content(ReadAsset("app.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/session", (HttpContext ctx) => Results.Json(new { authenticated = IsAuthenticated(ctx) }));
        app.MapPost("/api/login", async (HttpContext ctx) =>
        {
            if (!ValidMutation(ctx)) return Results.StatusCode(403);
            if (TooManyFailedLogins()) return Results.StatusCode(429);
            LoginRequest? request;
            try { request = await ctx.Request.ReadFromJsonAsync<LoginRequest>(); }
            catch (Exception) { return Results.BadRequest(); }
            var expected = GetAccessCode();
            var supplied = request?.Code?.Trim() ?? "";
            var good = supplied.Length == expected.Length &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));
            if (!good)
            {
                RecordFailedLogin();
                return Results.Unauthorized();
            }
            var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions[session] = DateTimeOffset.UtcNow.AddHours(12);
            ctx.Response.Cookies.Append(CookieName, session, new CookieOptions
            {
                HttpOnly = true, SameSite = SameSiteMode.Strict,
                Secure = ctx.Request.IsHttps ||
                    ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) ||
                    ctx.Request.Headers["X-Forwarded-Proto"] == "https",
                MaxAge = TimeSpan.FromHours(12), Path = "/"
            });
            return Results.Ok();
        });
        app.MapPost("/api/token-login", async (HttpContext ctx) =>
        {
            if (!IsPagesOrigin(ctx) || !ValidMutation(ctx)) return Results.StatusCode(403);
            if (TooManyFailedLogins()) return Results.StatusCode(429);
            LoginRequest? request;
            try { request = await ctx.Request.ReadFromJsonAsync<LoginRequest>(); }
            catch (Exception) { return Results.BadRequest(); }
            if (!MatchesAccessCode(request?.Code))
            {
                RecordFailedLogin();
                return Results.Unauthorized();
            }
            var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions[session] = DateTimeOffset.UtcNow.AddHours(12);
            return Results.Json(new { token = session });
        });
        app.MapPost("/api/logout", (HttpContext ctx) =>
        {
            if (!ValidMutation(ctx)) return Results.StatusCode(403);
            if (TryGetSession(ctx, out var session))
                _sessions.TryRemove(session, out _);
            ctx.Response.Cookies.Delete(CookieName);
            return Results.Ok();
        });
        app.MapGet("/api/accounts", (HttpContext ctx) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            return Results.Json(_accounts.LoadAccounts().Where(a => a.IsActive)
                .Select(a => new { id = a.Id, label = a.AccountLabel, address = a.Username }));
        });
        app.MapGet("/api/folder-tabs", async (HttpContext ctx, Guid? accountId) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            var accountIds = _accounts.LoadAccounts().Where(a => a.IsActive &&
                (accountId == null || a.Id == accountId)).Select(a => a.Id).ToHashSet();
            if (accountId != null && accountIds.Count == 0) return Results.NotFound();
            var folders = await _store.LoadFoldersAsync();
            var tabs = BuildFolderTabs(folders.Where(pair => accountIds.Contains(pair.Key))
                .SelectMany(pair => pair.Value));
            return Results.Json(tabs.Select(tab => new { id = tab.Id, label = tab.Label, unread = tab.Unread }));
        });
        app.MapGet("/api/messages", async (HttpContext ctx, int? offset, int? limit, Guid? accountId, string? q, string? view) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            var skip = Math.Max(offset ?? 0, 0);
            var take = Math.Clamp(limit ?? 40, 1, 100);
            var search = q?.Trim() ?? "";
            if (search.Length > 120 || search.IndexOfAny(['*', '?']) >= 0)
                return Results.BadRequest("Search text is too long or contains unsupported wildcards.");
            var accounts = _accounts.LoadAccounts().Where(a => a.IsActive &&
                (accountId == null || a.Id == accountId)).ToList();
            if (accountId != null && accounts.Count == 0) return Results.NotFound();
            if (accounts.Count == 0) return Results.Json(new { hasMore = false, total = 0, messages = Array.Empty<object>() });
            if (_store is not ILocalMailboxStore mailboxStore)
                return Results.Problem("Local message search is unavailable.", statusCode: 503);
            var accountIds = accounts.Select(a => a.Id).ToArray();
            var foldersByAccount = await _store.LoadFoldersAsync();
            // Scheduled contains future-dated outgoing mail and reminders. It is not received mail.
            var excludedFolders = foldersByAccount.Where(pair => accountIds.Contains(pair.Key))
                .SelectMany(pair => pair.Value)
                .Where(folder => !folder.IsHeader && !folder.IsContainer &&
                    folder.Kind == SpecialFolderKind.Scheduled)
                .Select(folder => new LocalFolderScope(folder.AccountId, folder.FullName))
                .ToArray();
            IReadOnlyCollection<LocalFolderScope>? folderScopes = null;
            if (!string.IsNullOrWhiteSpace(view) && view != "all")
            {
                var tab = BuildFolderTabs(foldersByAccount.Where(pair => accountIds.Contains(pair.Key))
                    .SelectMany(pair => pair.Value)).FirstOrDefault(tab => tab.Id == view);
                if (tab == null) return Results.BadRequest("Unknown folder view.");
                folderScopes = tab.Scopes;
                if (folderScopes.Count == 0)
                    return Results.Json(new { hasMore = false, total = 0, messages = Array.Empty<object>() });
            }
            var page = search.Length == 0
                ? await mailboxStore.LoadLocalPageAsync(accountId, null, take, skip,
                    accountIds: accountIds, folderScopes: folderScopes,
                    excludedFolderScopes: excludedFolders, ct: ctx.RequestAborted)
                : await mailboxStore.SearchLocalMessagesAsync(new LocalSearchQuery(search,
                    AccountId: accountId, AccountIds: accountIds, FolderScopes: folderScopes,
                    ExcludedFolderScopes: excludedFolders, Limit: take, Offset: skip), ctx.RequestAborted);
            var folderLabels = foldersByAccount
                .SelectMany(pair => pair.Value.Select(folder => (pair.Key, folder)))
                .Where(item => !item.folder.IsHeader && !item.folder.IsContainer)
                .GroupBy(item => (item.Key, item.folder.FullName))
                .ToDictionary(group => group.Key, group => FolderLeaf(group.First().folder.DisplayName));
            return Results.Json(new
            {
                hasMore = (long)skip + page.Messages.Count < page.TotalMatches,
                total = page.TotalMatches,
                messages = page.Messages.Select(m => new
                {
                    accountId = m.AccountId, folder = m.FolderName, id = m.MessageId,
                    folderLabel = folderLabels.TryGetValue((m.AccountId, m.FolderName), out var label) &&
                        !string.IsNullOrWhiteSpace(label) ? label : FolderLeaf(m.FolderName),
                    from = m.From, to = m.To,
                    subject = m.Subject, date = m.Date, unread = !m.IsRead,
                    preview = m.Preview, hasAttachments = m.HasAttachments,
                    outgoing = m.IsOutgoing
                })
            });
        });
        app.MapGet("/api/message", async (HttpContext ctx, Guid accountId, string folder, string id) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            var detail = await LoadMessageAsync(accountId, folder, id);
            if (detail == null) return Results.NotFound();
            if (!detail.IsRead)
            {
                await _store.UpdateIsReadAsync(accountId, folder, id, true);
                MessageRead?.Invoke(accountId, folder, id);
                // Match the desktop reader: update the local view immediately and sync Seen to
                // the server without making the remote reader wait for an IMAP round-trip.
                if (_activity.CanReceive && _mail != null)
                {
                    var serverFolder = await _store.GetSnoozedOriginalFolderAsync(accountId, folder, id,
                        ctx.RequestAborted) ?? folder;
                    _mail.MarkReadAsync(accountId, serverFolder, id)
                        .LogFaults("private remote: mark read on server");
                }
            }
            var body = string.IsNullOrWhiteSpace(detail.PlainTextBody)
                ? HtmlStripper.ToPlainText(detail.HtmlBody ?? "") : detail.PlainTextBody;
            return Results.Json(new
            {
                accountId, folder, id, detail.From, detail.To, detail.Cc, detail.Subject,
                detail.Date, body, hasAttachments = detail.VisibleAttachments.Count > 0,
                attachments = detail.VisibleAttachments.Select(a => a.FileName)
            });
        });
        app.MapGet("/api/attachment", async (HttpContext ctx, Guid accountId, string folder,
            string id, int index) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            var detail = await LoadMessageAsync(accountId, folder, id);
            if (detail == null) return Results.NotFound();
            var attachments = detail.VisibleAttachments;
            if (index < 0 || index >= attachments.Count) return Results.NotFound();
            var attachment = attachments[index];
            const long maxBytes = 50L * 1024 * 1024;
            if (attachment.FileSize > maxBytes)
                return Results.Problem("Attachment exceeds the 50 MB remote limit.", statusCode: 413);
            byte[] content;
            try
            {
                if (attachment.Content != null) content = attachment.Content;
                else if (!string.IsNullOrWhiteSpace(attachment.PartSpecifier) &&
                    (_activity.CanReceive || _accounts.LoadAccounts().Any(account =>
                        account.Id == accountId && account.BackendKind is
                            (BackendKind.Pop3Smtp or BackendKind.LocalArchive))))
                    content = await _mail.DownloadAttachmentAsync(accountId, folder, id,
                        attachment.PartSpecifier, ctx.RequestAborted);
                else return Results.Problem("Attachment is unavailable while EQM is offline.", statusCode: 503);
            }
            catch (FileNotFoundException) { return Results.NotFound("Attachment file is missing."); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                LogService.Log("Private remote attachment download", ex);
                return Results.Problem("Attachment could not be opened. Check EQM's log.", statusCode: 502);
            }
            if (content.LongLength > maxBytes)
                return Results.Problem("Attachment exceeds the 50 MB remote limit.", statusCode: 413);
            var safeName = AttachmentSafety.SanitizeFileName(attachment.FileName);
            return Results.File(content, "application/octet-stream", safeName);
        });
        app.MapGet("/api/compose", async (HttpContext ctx, string kind, Guid accountId, string folder, string id) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            if (kind is not ("reply" or "forward")) return Results.BadRequest();
            var detail = await LoadMessageAsync(accountId, folder, id);
            if (detail == null) return Results.NotFound();
            var draft = kind == "reply"
                ? ComposeViewModel.CreateReply(detail, accountId)
                : ComposeViewModel.CreateForward(detail, accountId);
            return Results.Json(new { to = draft.To, subject = draft.Subject, body = draft.Body,
                hasAttachments = detail.VisibleAttachments.Count > 0 });
        });
        app.MapPost("/api/send", async (HttpContext ctx) =>
        {
            if (!IsAuthenticated(ctx)) return Results.Unauthorized();
            if (!ValidMutation(ctx)) return Results.StatusCode(403);
            if (!_activity.CanSend) return Results.Problem("EQM is offline or in backup maintenance.", statusCode: 503);
            SendRequest? request;
            try { request = await ctx.Request.ReadFromJsonAsync<SendRequest>(); }
            catch (Exception) { return Results.BadRequest(); }
            if (request == null || request.Kind is not ("new" or "reply" or "forward") ||
                request.To?.Length > 2000 || request.Cc?.Length > 2000 || request.Bcc?.Length > 2000 ||
                request.Subject?.Length > 1000 || request.Body?.Length > 100_000 ||
                !ValidRecipients(request.To, required: true) ||
                !ValidRecipients(request.Cc) || !ValidRecipients(request.Bcc)) return Results.BadRequest();
            var account = _accounts.LoadAccounts().FirstOrDefault(a => a.Id == request.AccountId && a.IsActive);
            if (account == null || !EmailAddressValidator.IsValid(account.Username)) return Results.BadRequest();
            ComposeModel compose;
            if (request.Kind == "new")
                compose = new ComposeModel { AccountId = account.Id };
            else
            {
                if (request.SourceAccountId is not { } sourceId ||
                    string.IsNullOrWhiteSpace(request.SourceFolder) ||
                    string.IsNullOrWhiteSpace(request.SourceMessageId)) return Results.BadRequest();
                var detail = await LoadMessageAsync(sourceId, request.SourceFolder, request.SourceMessageId);
                if (detail == null) return Results.NotFound();
                compose = request.Kind == "reply"
                    ? ComposeViewModel.CreateReply(detail, account.Id)
                    : ComposeViewModel.CreateForward(detail, account.Id);
            }
            compose.To = request.To!.Trim();
            compose.Cc = request.Cc?.Trim() ?? "";
            compose.Bcc = request.Bcc?.Trim() ?? "";
            compose.Subject = request.Subject?.Trim() ?? "";
            compose.Body = request.Body ?? "";
            compose.Mode = ComposeMode.PlainText;
            compose.HtmlBody = null;
            compose.Attachments = []; // Remote forwarding never silently sends inaccessible attachments.
            var delay = Math.Clamp(_config.Load().DelaySendingMessagesSeconds, 0, 600);
            var notBefore = delay > 0 ? DateTimeOffset.UtcNow.AddSeconds(delay) : (DateTimeOffset?)null;
            var queueId = await _queue.QueueImmediateAsync(compose, notBeforeUtc: notBefore);
            return Results.Json(new { queueId, status = "queued" });
        });
    }

    private async Task<MailMessageDetail?> LoadMessageAsync(Guid accountId, string folder, string id)
    {
        if (folder.Length > 500 || id.Length > 2000 ||
            !_accounts.LoadAccounts().Any(a => a.Id == accountId && a.IsActive)) return null;
        var folders = await _store.LoadFoldersAsync();
        if (!folders.TryGetValue(accountId, out var available) ||
            !available.Any(candidate => !candidate.IsHeader && !candidate.IsContainer &&
                candidate.FullName.Equals(folder, StringComparison.Ordinal))) return null;
        var detail = await _store.LoadDetailAsync(accountId, folder, id);
        if (detail != null && (!string.IsNullOrEmpty(detail.PlainTextBody) || !string.IsNullOrEmpty(detail.HtmlBody)))
            return detail;
        if (!_activity.CanReceive) return detail;
        // Remote reading must not change the original message's Seen flag.
        try { return await _mail.PrefetchMessageDetailAsync(accountId, folder, id); }
        catch (Exception ex) { LogService.Log("Private remote message detail fetch", ex); return detail; }
    }

    private bool IsAuthenticated(HttpContext ctx)
    {
        if (!TryGetSession(ctx, out var token) ||
            !_sessions.TryGetValue(token, out var until)) return false;
        if (until > DateTimeOffset.UtcNow) return true;
        _sessions.TryRemove(token, out _);
        return false;
    }

    private bool IsMcpAuthenticated(HttpContext ctx)
    {
        var stored = _credentials.GetSecret(_mcpCredentialKey);
        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(stored) || stored.Length != 64 ||
            !authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
            authorization.Length != stored.Length + 7) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(stored), Encoding.ASCII.GetBytes(authorization[7..]));
    }

    internal IReadOnlyList<AccountModel> McpActiveAccounts() =>
        _accounts.LoadAccounts().Where(account => account.IsActive).ToArray();

    internal async Task<IReadOnlyList<MailFolderModel>> McpFoldersAsync(Guid accountId)
    {
        var folders = await _store.LoadFoldersAsync();
        return folders.TryGetValue(accountId, out var available)
            ? available.Where(folder => !folder.IsHeader && !folder.IsContainer).ToArray()
            : [];
    }

    internal async Task<LocalSearchPage> McpSearchAsync(string query, Guid? accountId,
        int limit, int offset, CancellationToken ct, DateTimeOffset? dateFrom = null,
        DateTimeOffset? dateToExclusive = null, bool? hasAttachments = null,
        string? attachmentExtension = null, string? folder = null)
    {
        if (_store is not ILocalMailboxStore mailboxStore)
            throw new NotSupportedException("Local message search is unavailable.");
        var active = McpActiveAccounts();
        var ids = active.Where(account => accountId == null || account.Id == accountId)
            .Select(account => account.Id).ToArray();
        if (ids.Length == 0) return new LocalSearchPage([], false);
        var folders = await _store.LoadFoldersAsync();
        var excluded = folders.Where(pair => ids.Contains(pair.Key)).SelectMany(pair => pair.Value)
            .Where(folder => !folder.IsHeader && !folder.IsContainer &&
                folder.Kind == SpecialFolderKind.Scheduled)
            .Select(folder => new LocalFolderScope(folder.AccountId, folder.FullName)).ToArray();
        return await mailboxStore.SearchLocalMessagesPageAsync(new LocalSearchQuery(query,
            AccountId: accountId, AccountIds: ids, ExcludedFolderScopes: excluded,
            FolderName: folder, DateFrom: dateFrom, DateToExclusive: dateToExclusive,
            HasAttachments: hasAttachments, AttachmentExtension: attachmentExtension,
            SearchAttachmentContent: true, ExcludeFutureReminders: true,
            Limit: limit, Offset: offset), ct);
    }

    internal Task<MailMessageDetail?> McpReadMessageAsync(Guid accountId, string folder, string id) =>
        LoadMessageAsync(accountId, folder, id);

    internal Task<IReadOnlyList<McpAttachmentRow>> McpAttachmentRowsAsync(
        IReadOnlyList<MailMessageSummary> messages, CancellationToken ct) =>
        _store is LocalStoreService local ? local.LoadMcpAttachmentsAsync(messages, ct)
            : Task.FromResult<IReadOnlyList<McpAttachmentRow>>([]);

    internal Task<IReadOnlyList<ExtractedAttachmentText>> McpAttachmentTextAsync(
        Guid accountId, string folder, string id, string name, string? sourcePath,
        CancellationToken ct) =>
        _store is LocalStoreService local
            ? local.LoadMcpAttachmentTextAsync(accountId, folder, id, name, sourcePath, ct)
            : Task.FromResult<IReadOnlyList<ExtractedAttachmentText>>([]);

    internal Task<string?> McpCachedHashAsync(string path, long length, long modifiedTicks,
        CancellationToken ct) => _store is LocalStoreService local
            ? local.GetCachedAttachmentHashAsync(path, length, modifiedTicks, ct)
            : Task.FromResult<string?>(null);

    internal Task McpSaveHashAsync(string path, long length, long modifiedTicks, string sha256,
        CancellationToken ct) => _store is LocalStoreService local
            ? local.SaveAttachmentHashAsync(path, length, modifiedTicks, sha256, ct)
            : Task.CompletedTask;

    internal static string FolderLeaf(string folder)
    {
        var separator = folder.LastIndexOfAny(['/', '\\']);
        return separator >= 0 && separator + 1 < folder.Length ? folder[(separator + 1)..] : folder;
    }

    private sealed record RemoteFolderTab(string Id, string Label, long Unread,
        IReadOnlyCollection<LocalFolderScope> Scopes);

    private static IReadOnlyList<RemoteFolderTab> BuildFolderTabs(IEnumerable<MailFolderModel> folders)
    {
        var physical = folders.Where(folder => !folder.IsHeader && !folder.IsContainer).ToArray();
        static LocalFolderScope Scope(MailFolderModel folder) => new(folder.AccountId, folder.FullName);
        static long Unread(IEnumerable<MailFolderModel> selected) =>
            selected.Where(folder => !folder.SuppressUnreadCount).Sum(folder => (long)folder.UnreadCount);
        var incoming = physical.Where(folder => folder.Kind == SpecialFolderKind.Inbox ||
            folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)).ToArray();
        var outgoing = physical.Where(folder => folder.Kind == SpecialFolderKind.Sent ||
            FolderLeaf(folder.FullName).Equals("Out", StringComparison.OrdinalIgnoreCase)).ToArray();
        var tabs = new List<RemoteFolderTab>
        {
            new("all", "Todos", Unread(physical.Where(folder =>
                folder.Kind != SpecialFolderKind.Scheduled)), []),
            new("in", "In", Unread(incoming), incoming.Select(Scope).ToArray()),
            new("out", "Out", Unread(outgoing), outgoing.Select(Scope).ToArray())
        };
        var custom = physical.Where(folder => folder.Kind == SpecialFolderKind.None &&
                !incoming.Contains(folder) && !outgoing.Contains(folder))
            .GroupBy(folder => FolderLeaf(folder.FullName), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => Unread(group))
            .ThenByDescending(group => group.Sum(folder => (long)folder.MessageCount))
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Take(2);
        tabs.AddRange(custom.Select(group => new RemoteFolderTab("folder:" + group.Key,
            group.Key, Unread(group), group.Select(Scope).ToArray())));
        return tabs;
    }

    private static bool ValidMutation(HttpContext ctx)
    {
        if (ctx.Request.Headers["X-QuickMail-Request"] != "1" ||
            ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return false;
        var origin = ctx.Request.Headers.Origin.ToString();
        return origin.Length == 0 || IsPagesOrigin(ctx) ||
            Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Host.Equals(ctx.Request.Host.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPagesOrigin(HttpContext ctx) =>
        ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) &&
        ctx.Request.Headers.Origin.ToString().Equals(PagesOrigin, StringComparison.Ordinal);

    private static bool TryGetSession(HttpContext ctx, out string token)
    {
        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.Ordinal) &&
            authorization.Length == 71) // 7-byte prefix + 64 hex digits
        {
            token = authorization[7..];
            return true;
        }
        if (ctx.Request.Cookies.TryGetValue(CookieName, out var cookie) && cookie != null)
        {
            token = cookie;
            return true;
        }
        token = "";
        return false;
    }

    private bool MatchesAccessCode(string? supplied)
    {
        var expected = GetAccessCode();
        var trimmed = supplied?.Trim() ?? "";
        return trimmed.Length == expected.Length &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(trimmed),
                Encoding.UTF8.GetBytes(expected));
    }

    private static bool ValidRecipients(string? value, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return !required;
        if (value.Length > 2000 || !InternetAddressList.TryParse(value, out var list) ||
            list.Count is < 1 or > 30) return false;
        return list.All(a => a is MailboxAddress mailbox && EmailAddressValidator.IsValid(mailbox.Address));
    }

    private bool TooManyFailedLogins()
    {
        lock (_loginGate)
        {
            while (_failedLogins.Count > 0 && _failedLogins.Peek() < DateTimeOffset.UtcNow.AddMinutes(-5))
                _failedLogins.Dequeue();
            return _failedLogins.Count >= 8;
        }
    }

    private void RecordFailedLogin()
    {
        lock (_loginGate) _failedLogins.Enqueue(DateTimeOffset.UtcNow);
    }

    private static string ReadAsset(string name)
    {
        using var stream = typeof(PrivateRemoteAccessService).Assembly.GetManifestResourceStream(
            "QuickMail.Assets.Remote." + name) ?? throw new FileNotFoundException(name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_host != null)
            {
                var host = _host;
                _host = null;
                // App.OnExit synchronously waits on the WPF dispatcher. Host shutdown must begin
                // on a thread without that dispatcher context; ConfigureAwait(false) on the outer
                // await alone cannot prevent StopAsync itself from capturing it internally.
                await Task.Run(async () =>
                {
                    await host.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    await host.DisposeAsync().ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            _sessions.Clear();
        }
        finally { _lifecycle.Release(); }
    }
}
