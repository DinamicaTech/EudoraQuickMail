namespace QuickMail.Services;

/// <summary>Keep automatic move rules sender-specific on shared mail domains.</summary>
internal static class QuickMoveRuleSenderCriterion
{
    internal static string From(string? sender)
    {
        var address = SpamPolicy.Address(sender ?? string.Empty);
        if (address.Length == 0) return string.Empty;

        var domain = SpamPolicy.Domain(address);
        return SpamPolicy.CanBlockDomain(domain) && !SharedEmailDomainCatalog.IsSharedOrDisposable(domain)
            ? "@" + domain
            : address;
    }
}
