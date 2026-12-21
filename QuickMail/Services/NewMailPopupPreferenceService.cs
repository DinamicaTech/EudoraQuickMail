using System.IO;
using System.Text.Json;
using MimeKit;

namespace QuickMail.Services;

/// <summary>Profile-scoped, explicit sender/domain exclusions for new-mail pop-ups.</summary>
public sealed class NewMailPopupPreferenceService
{
    private sealed record SavedPreferences(string[] Senders, string[] Domains);

    private readonly string _path;
    private readonly object _gate = new();
    private readonly HashSet<string> _senders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _domains = new(StringComparer.OrdinalIgnoreCase);

    public NewMailPopupPreferenceService(ProfileContext profile)
    {
        _path = Path.Combine(profile.ProfileDir, "new-mail-popup-preferences.json");
        try
        {
            if (!File.Exists(_path)) return;
            var saved = JsonSerializer.Deserialize<SavedPreferences>(File.ReadAllText(_path));
            foreach (var sender in saved?.Senders ?? [])
                if (TryAddress(sender, out var address, out _)) _senders.Add(address);
            foreach (var domain in saved?.Domains ?? [])
                if (CanSuppressDomain(domain)) _domains.Add(domain.Trim().ToLowerInvariant());
        }
        catch (Exception ex)
        {
            LogService.Log("Load new-mail pop-up preferences", ex);
        }
    }

    public bool IsSuppressed(string? from)
    {
        if (!TryAddress(from, out var address, out var domain)) return false;
        lock (_gate) return _senders.Contains(address) || _domains.Contains(domain);
    }

    public (bool Sender, bool Domain) GetSuppression(string? from)
    {
        if (!TryAddress(from, out var address, out var domain)) return (false, false);
        lock (_gate) return (_senders.Contains(address), _domains.Contains(domain));
    }

    /// <summary>Domain-wide exclusions are limited to organization-owned mail domains.</summary>
    public static bool CanSuppressDomain(string? domain) =>
        !string.IsNullOrWhiteSpace(domain) && SpamPolicy.CanBlockDomain(domain.Trim()) &&
        !SharedEmailDomainCatalog.IsSharedOrDisposable(domain);

    public IReadOnlyList<string> SuppressedSenders
    {
        get { lock (_gate) return _senders.OrderBy(x => x).ToArray(); }
    }

    public IReadOnlyList<string> SuppressedDomains
    {
        get { lock (_gate) return _domains.OrderBy(x => x).ToArray(); }
    }

    public void SuppressSender(string from)
    {
        if (!TryAddress(from, out var address, out _)) throw new ArgumentException("Invalid sender address.", nameof(from));
        lock (_gate)
        {
            if (!_senders.Add(address)) return;
            try { Save(); }
            catch { _senders.Remove(address); throw; }
        }
    }

    public void SuppressDomain(string from)
    {
        if (!TryAddress(from, out _, out var domain)) throw new ArgumentException("Invalid sender address.", nameof(from));
        if (!CanSuppressDomain(domain))
            throw new InvalidOperationException("Domain-wide pop-up exclusions are not allowed for shared mail providers. Exclude the individual sender instead.");
        lock (_gate)
        {
            if (!_domains.Add(domain)) return;
            try { Save(); }
            catch { _domains.Remove(domain); throw; }
        }
    }

    public void EnableSender(string sender)
    {
        if (!TryAddress(sender, out var address, out _)) throw new ArgumentException("Invalid sender address.", nameof(sender));
        lock (_gate)
        {
            if (!_senders.Remove(address)) return;
            try { Save(); }
            catch { _senders.Add(address); throw; }
        }
    }

    public void EnableDomain(string domain)
    {
        if (!IsValidDomain(domain)) throw new ArgumentException("Invalid domain.", nameof(domain));
        domain = domain.Trim().ToLowerInvariant();
        lock (_gate)
        {
            if (!_domains.Remove(domain)) return;
            try { Save(); }
            catch { _domains.Add(domain); throw; }
        }
    }

    /// <summary>Remove both applicable exclusions so the selected sender can pop up again.</summary>
    public void Enable(string from)
    {
        if (!TryAddress(from, out var address, out var domain)) throw new ArgumentException("Invalid sender address.", nameof(from));
        lock (_gate)
        {
            var hadSender = _senders.Remove(address);
            var hadDomain = _domains.Remove(domain);
            if (!hadSender && !hadDomain) return;
            try { Save(); }
            catch
            {
                if (hadSender) _senders.Add(address);
                if (hadDomain) _domains.Add(domain);
                throw;
            }
        }
    }

    private void Save() => AtomicJsonFile.Write(_path,
        new SavedPreferences(_senders.OrderBy(x => x).ToArray(), _domains.OrderBy(x => x).ToArray()));

    private static bool TryAddress(string? from, out string address, out string domain)
    {
        address = domain = string.Empty;
        if (string.IsNullOrWhiteSpace(from)) return false;
        if (!MailboxAddress.TryParse(from, out var mailbox)) return false;
        address = mailbox.Address.Trim().ToLowerInvariant();
        var at = address.LastIndexOf('@');
        if (at < 1 || at == address.Length - 1) return false;
        domain = address[(at + 1)..];
        return IsValidDomain(domain);
    }

    private static bool IsValidDomain(string? domain) =>
        !string.IsNullOrWhiteSpace(domain) && Uri.CheckHostName(domain.Trim()) == UriHostNameType.Dns;
}
