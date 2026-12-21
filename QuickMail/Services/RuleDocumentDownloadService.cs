using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using QuickMail.Helpers;
using QuickMail.Models;

namespace QuickMail.Services;

internal sealed record RuleDocumentLink(string Label, Uri Url)
{
    public string Display => $"{Label}  —  {Url.Host}{Url.AbsolutePath}";
}

/// <summary>Extracts one configured HTML link and materializes its PDF as a local attachment.</summary>
internal static class RuleDocumentDownloadService
{
    private const int MaxPdfBytes = 20 * 1024 * 1024;
    private static readonly Regex Anchor = new(@"<a\b(?<attrs>[^>]*)>(?<body>.*?)</a\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));
    private static readonly Regex Href = new(@"\bhref\s*=\s*(?:""(?<url>[^""]*)""|'(?<url>[^']*)'|(?<url>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly Regex Tags = new(@"<[^>]*>", RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    internal static IReadOnlyList<RuleDocumentLink> ExtractLinks(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];
        var result = new List<RuleDocumentLink>();
        foreach (Match anchor in Anchor.Matches(html))
        {
            var href = Href.Match(anchor.Groups["attrs"].Value);
            if (!href.Success) continue;
            var address = WebUtility.HtmlDecode(href.Groups["url"].Value);
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps) continue;
            var label = NormalizeLabel(WebUtility.HtmlDecode(Tags.Replace(anchor.Groups["body"].Value, " ")));
            if (label.Length == 0) continue; // An unlabeled link cannot be selected reliably.
            result.Add(new RuleDocumentLink(label, url));
        }
        return result.DistinctBy(link => (link.Label.ToLowerInvariant(), link.Url.AbsoluteUri)).ToList();
    }

    internal static void ValidateSelector(RuleActionStep step)
    {
        if (string.IsNullOrWhiteSpace(step.DocumentLinkText) ||
            string.IsNullOrWhiteSpace(step.DocumentLinkHost))
            throw new InvalidOperationException("Choose a labeled link from an example message for Download URL document.");
        if (Uri.CheckHostName(step.DocumentLinkHost) != UriHostNameType.Dns ||
            (step.DocumentLinkPath is not null && !step.DocumentLinkPath.StartsWith('/')))
            throw new InvalidOperationException("The selected document link is invalid.");
    }

    internal static RuleDocumentLink FindLink(RuleActionStep step, string? html)
    {
        ValidateSelector(step);
        var matches = ExtractLinks(html).Where(link =>
            string.Equals(link.Label, NormalizeLabel(step.DocumentLinkText!), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(link.Url.Host, step.DocumentLinkHost, StringComparison.OrdinalIgnoreCase) &&
            (step.DocumentLinkPath is null ||
             string.Equals(link.Url.AbsolutePath, step.DocumentLinkPath, StringComparison.OrdinalIgnoreCase))).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException(matches.Count == 0
                ? "The configured document link was not found in this message."
                : "More than one link matches the configured document link; no URL was downloaded.");
        return matches[0];
    }

    internal static async Task DownloadForMessageAsync(MailRule rule, MailMessageSummary message,
        IMailService mail, ILocalStoreService store, CancellationToken ct)
    {
        if (store is not LocalStoreService local)
            throw new InvalidOperationException("Download URL document requires the local mail database.");
        var step = rule.GetActionSteps().Single(a => a.Action == RuleAction.DownloadUrlDocument);
        var linkKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{rule.Id:N}\n{step.DocumentLinkText}\n{step.DocumentLinkHost}\n{step.DocumentLinkPath}"))).ToLowerInvariant();

        var detail = await store.LoadDetailAsync(message.AccountId, message.FolderName, message.MessageId);
        if (detail?.Attachments.Any(a => a.DownloadedLinkKey == linkKey) == true) return;
        if (detail is null || string.IsNullOrWhiteSpace(detail.HtmlBody))
        {
            detail = await mail.PrefetchMessageDetailAsync(message.AccountId, message.FolderName, message.MessageId, ct);
            await store.UpsertDetailAsync(detail);
        }
        var link = FindLink(step, detail.HtmlBody);
        var (pdf, fileName) = await DownloadPdfAsync(link.Url, link.Label, ct);
        await local.AddRuleDownloadedDocumentAsync(detail, linkKey, fileName, pdf, ct);
    }

    internal static async Task<(byte[] Pdf, string FileName)> DownloadPdfAsync(Uri start, string label,
        CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            ConnectCallback = async (context, token) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token);
                foreach (var address in addresses.Where(address => !IsPrivateAddress(address)))
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(address, context.DnsEndPoint.Port, token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); }
                }
                throw new InvalidOperationException("The document link did not resolve to a reachable public address.");
            },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
        var current = start;
        for (var hop = 0; hop <= 8; hop++)
        {
            EnsurePublicHttps(current);
            using var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (response.Headers.Location is null || hop == 8)
                    throw new InvalidOperationException("The document link has too many redirects or no redirect target.");
                current = new Uri(current, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxPdfBytes)
                throw new InvalidOperationException("The linked PDF exceeds the 20 MB limit.");
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            using var destination = new MemoryStream();
            var buffer = new byte[81920];
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) > 0)
            {
                if (destination.Length + count > MaxPdfBytes)
                    throw new InvalidOperationException("The linked PDF exceeds the 20 MB limit.");
                destination.Write(buffer, 0, count);
            }
            var bytes = destination.ToArray();
            if (bytes.Length < 5 || Encoding.ASCII.GetString(bytes, 0, 5) != "%PDF-")
                throw new InvalidOperationException("The selected URL did not return a PDF document.");
            var name = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName;
            name = string.IsNullOrWhiteSpace(name) ? current.Segments.LastOrDefault() : name.Trim('"');
            if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                name = label + ".pdf";
            if (name.Length > 150) name = name[..146] + ".pdf";
            return (bytes, AttachmentSafety.SanitizeFileName(name));
        }
        throw new InvalidOperationException("The document link has too many redirects.");
    }

    private static void EnsurePublicHttps(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps || url.Port != 443 || url.UserInfo.Length > 0 ||
            url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            url.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(url.Host, out _))
            throw new InvalidOperationException("Document links must use public HTTPS hosts on port 443.");
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv4MappedToIPv6) return IsPrivateAddress(address.MapToIPv4());
            var bytes = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
                (bytes[0] & 0xFE) == 0xFC;
        }
        var v4 = address.GetAddressBytes();
        return v4[0] is 0 or 10 or 127 or >= 224 ||
            (v4[0] == 169 && v4[1] == 254) ||
            (v4[0] == 172 && v4[1] is >= 16 and <= 31) ||
            (v4[0] == 192 && v4[1] == 168) ||
            (v4[0] == 100 && v4[1] is >= 64 and <= 127) ||
            (v4[0] == 198 && v4[1] is 18 or 19);
    }

    private static string NormalizeLabel(string label) => Whitespace.Replace(label, " ").Trim();
}
