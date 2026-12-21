using System.Text.Json;
using QuickMail.Models;
using QuickMail.Services;
using Xunit;

namespace QuickMail.Tests;

public sealed class RuleDocumentDownloadTests
{
    [Fact]
    public void ExtractAndSelectLink_UsesVisibleLabelAndHostNotChangingTrackingToken()
    {
        const string html = "<a href=\"https://click.example.com/?qs=first&amp;other=1\"><span>Download</span> invoice</a>" +
            "<a href='https://click.example.com/?qs=other'>Unsubscribe</a>";
        var choice = Assert.Single(RuleDocumentDownloadService.ExtractLinks(html), link => link.Label == "Download invoice");
        var step = new RuleActionStep { Action = RuleAction.DownloadUrlDocument,
            DocumentLinkText = choice.Label, DocumentLinkHost = choice.Url.Host,
            DocumentLinkPath = choice.Url.AbsolutePath };

        var later = RuleDocumentDownloadService.FindLink(step,
            "<a href='https://click.example.com/?qs=new-token'>Download invoice</a>");

        Assert.Equal("qs=new-token", later.Url.Query.TrimStart('?'));
        Assert.Throws<InvalidOperationException>(() => RuleDocumentDownloadService.FindLink(step,
            "<a href='https://click.example.com/?qs=other'>Unsubscribe</a>"));

        step.DocumentLinkPath = null;
        var changedPath = RuleDocumentDownloadService.FindLink(step,
            "<a href='https://click.example.com/billing/new-id'>Download invoice</a>");
        Assert.Equal("/billing/new-id", changedPath.Url.AbsolutePath);
    }

    [Fact]
    public void Selector_PersistsInRuleActions()
    {
        var rule = new MailRule { Name = "Invoice", Action = RuleAction.DownloadUrlDocument,
            DocumentLinkText = "Download invoice", DocumentLinkHost = "click.example.com",
            DocumentLinkPath = "/" };
        RuleService.ValidateActionSteps(rule);
        var restored = JsonSerializer.Deserialize<MailRule>(JsonSerializer.Serialize(rule))!;
        var step = Assert.Single(restored.GetActionSteps());
        Assert.Equal("Download invoice", step.DocumentLinkText);
        Assert.Equal("click.example.com", step.DocumentLinkHost);
    }

    [Fact]
    public void RepeatedIdenticalAnchorsAreOneChoice()
    {
        const string anchor = "<a href='https://click.example.com/?q=1'>Download invoice</a>";
        Assert.Single(RuleDocumentDownloadService.ExtractLinks(anchor + anchor));
    }

    [Fact]
    public void UnconfiguredSelectorCannotBeSaved()
    {
        var rule = new MailRule { Action = RuleAction.DownloadUrlDocument };
        Assert.Throws<InvalidOperationException>(() => RuleService.ValidateActionSteps(rule));
    }

    [Theory]
    [InlineData("http://example.com/invoice.pdf")]
    [InlineData("https://localhost/invoice.pdf")]
    [InlineData("https://127.0.0.1/invoice.pdf")]
    [InlineData("https://example.com:8443/invoice.pdf")]
    public async Task UnsafeDocumentHostsAreRejectedBeforeDownload(string url)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RuleDocumentDownloadService.DownloadPdfAsync(new Uri(url), "Invoice", TestContext.Current.CancellationToken));
    }
}
