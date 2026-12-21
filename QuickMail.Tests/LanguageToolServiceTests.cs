using System;
using QuickMail.Services;
using System.IO;
using Xunit;

namespace QuickMail.Tests;

public sealed class LanguageToolServiceTests
{
    [Fact]
    public void ParseAndApplyPreferredReplacements_UsesLanguageToolOffsetsFromRightToLeft()
    {
        const string json = """
            {"matches":[
              {"message":"Agreement","offset":3,"length":2,"replacements":[{"value":"are"}],"rule":{"id":"A"}},
              {"message":"Article","offset":0,"length":2,"replacements":[{"value":"They"}],"rule":{"id":"B"}}
            ]}
            """;

        var issues = LanguageToolService.ParseIssues(json);
        var corrected = LanguageToolService.ApplyPreferredReplacements("He is ready", issues);

        Assert.Equal(2, issues.Count);
        Assert.Equal("They are ready", corrected);
    }

    [Fact]
    public void ApplyPreferredReplacements_IgnoresAdviceWithoutAutomaticReplacement()
    {
        var issues = new[] { new GrammarIssue(0, 4, "Consider rephrasing", "STYLE", []) };
        Assert.Equal("Text", LanguageToolService.ApplyPreferredReplacements("Text", issues));
    }

    [Fact]
    public void ParseIssues_ExposesCategoryAndIssueTypeForReview()
    {
        const string json = """
            {"matches":[{"message":"Possible typo","offset":2,"length":4,
              "replacements":[{"value":"word"}],
              "rule":{"id":"SPELLING","issueType":"misspelling",
                "category":{"id":"TYPOS","name":"Possible Typo"}}}]}
            """;

        var issue = Assert.Single(LanguageToolService.ParseIssues(json));
        Assert.Equal("Possible Typo", issue.Category);
        Assert.Equal("misspelling", issue.IssueType);
        Assert.Equal("word", Assert.Single(issue.Replacements));
    }

    [Fact]
    public void HtmlProofreading_AppliesAcrossInlineFormattingWithoutFlatteningWholeMessage()
    {
        var source = File.ReadAllText(Path.Combine(
            RepoRoot(), "QuickMail", "Assets", "HugeRte", "editor.html"));
        var start = source.IndexOf("window.quickmailApplyProofreadingCorrections =", StringComparison.Ordinal);
        var end = source.IndexOf("const requestCatalanProofing =", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var bridge = source[start..end];

        Assert.Contains("ownerDocument.createRange()", bridge, StringComparison.Ordinal);
        Assert.Contains("range.toString() !== snapshot.text.slice(offset, end)", bridge, StringComparison.Ordinal);
        Assert.Contains("inlineTags.has(element.tagName)", bridge, StringComparison.Ordinal);
        Assert.Contains("edit.range.deleteContents()", bridge, StringComparison.Ordinal);
        Assert.DoesNotContain("A correction crosses HTML formatting", bridge, StringComparison.Ordinal);
    }

    [Fact]
    public void ProofreadingProviderChoicePersistsLocally()
    {
        var directory = Path.Combine(Path.GetTempPath(), "QuickMail-proofreading-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new ProofreadingSettingsStore(new ProfileContext(directory));
            Assert.Equal(ProofreadingProviderKind.Online, settings.Load());
            settings.Save(ProofreadingProviderKind.Local);
            Assert.Equal(ProofreadingProviderKind.Local, settings.Load());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void OnlineProofreadingConsent_IsRememberedAfterAcceptance()
    {
        var directory = Path.Combine(Path.GetTempPath(), "QuickMail-proofreading-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new ProfileContext(directory);
            Assert.False(new ProofreadingSettingsStore(profile).HasOnlineConsent());
            new ProofreadingSettingsStore(profile).SaveOnlineConsent();
            Assert.True(new ProofreadingSettingsStore(profile).HasOnlineConsent());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "QuickMail", "Assets")))
                return directory.FullName;
        throw new InvalidOperationException("Repo source tree not found.");
    }
}
