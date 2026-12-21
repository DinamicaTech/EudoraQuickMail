using System.IO;

namespace QuickMail.Services;

/// <summary>
/// Offline freemail snapshot used to prevent overly broad domain-wide actions.
/// It does not classify messages as spam or disposable and never contacts the network.
/// </summary>
internal static class SharedEmailDomainCatalog
{
    private static readonly Lazy<HashSet<string>> Free = new(() => Load("free.txt"));
    private static readonly Lazy<HashSet<string>> Disposable = new(() => Load("disposable.txt"));

    internal static bool IsSharedOrDisposable(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return false;
        var candidate = domain.Trim().TrimEnd('.').ToLowerInvariant();
        while (candidate.Length > 0)
        {
            if (Free.Value.Contains(candidate) || Disposable.Value.Contains(candidate)) return true;
            var dot = candidate.IndexOf('.');
            if (dot < 0) break;
            candidate = candidate[(dot + 1)..];
        }
        return false;
    }

    private static HashSet<string> Load(string fileName)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var resource = "QuickMail.Assets.EmailDomains." + fileName;
            using var stream = typeof(SharedEmailDomainCatalog).Assembly.GetManifestResourceStream(resource)
                ?? throw new FileNotFoundException("Bundled email-domain list is missing.", resource);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var domain = line.Trim();
                if (domain.Contains('.') && Uri.CheckHostName(domain) == UriHostNameType.Dns)
                    result.Add(domain);
            }
        }
        catch (Exception ex)
        {
            // The built-in SpamPolicy list remains the safe fallback if an asset is unavailable.
            LogService.Log("Load bundled shared email domains", ex);
        }
        return result;
    }
}
