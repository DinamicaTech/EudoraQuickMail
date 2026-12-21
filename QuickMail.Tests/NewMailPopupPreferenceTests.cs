using System;
using System.IO;
using QuickMail.Services;
using Xunit;

namespace QuickMail.Tests;

public sealed class NewMailPopupPreferenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "quickmail-popup-tests", Guid.NewGuid().ToString("N"));

    private NewMailPopupPreferenceService Create() => new(new ProfileContext(_dir));

    [Fact]
    public void SenderExclusion_IsExactAndPersists()
    {
        Create().SuppressSender("Alice <Alice@Example.com>");
        var reloaded = Create();
        Assert.True(reloaded.IsSuppressed("ALICE@example.com"));
        Assert.False(reloaded.IsSuppressed("bob@example.com"));
    }

    [Fact]
    public void DomainExclusion_CoversOtherSendersButNotOtherDomains()
    {
        Create().SuppressDomain("Alice <alice@Example.com>");
        var reloaded = Create();
        Assert.True(reloaded.IsSuppressed("bob@example.com"));
        Assert.False(reloaded.IsSuppressed("bob@other.example.com"));
    }

    [Fact]
    public void Enable_RemovesBothApplicableExclusions()
    {
        var preferences = Create();
        preferences.SuppressSender("alice@example.com");
        preferences.SuppressDomain("alice@example.com");
        preferences.Enable("alice@example.com");

        var reloaded = Create();
        Assert.False(reloaded.IsSuppressed("alice@example.com"));
        Assert.False(reloaded.IsSuppressed("bob@example.com"));
    }

    [Fact]
    public void InvalidSender_IsNeverSuppressed()
    {
        var preferences = Create();
        Assert.False(preferences.IsSuppressed("not an email"));
        Assert.Throws<ArgumentException>(() => preferences.SuppressSender("not an email"));
    }

    [Theory]
    [InlineData("person@gmail.com")]
    [InlineData("person@hotmail.es")]
    [InlineData("person@subdomain.outlook.com")]
    [InlineData("person@icloud.com")]
    [InlineData("person@web.de")]
    [InlineData("person@mailinator.com")]
    [InlineData("person@sub.10minutemail.com")]
    public void SharedProviderDomain_CannotBeSuppressed(string sender)
    {
        var preferences = Create();
        Assert.False(NewMailPopupPreferenceService.CanSuppressDomain(sender[(sender.IndexOf('@') + 1)..]));
        Assert.Throws<InvalidOperationException>(() => preferences.SuppressDomain(sender));
        Assert.Empty(preferences.SuppressedDomains);
        preferences.SuppressSender(sender);
        Assert.True(preferences.IsSuppressed(sender));
    }

    [Fact]
    public void BundledDomainSnapshot_DoesNotRequireNetworkAndAllowsOtherDomains()
    {
        Assert.False(NewMailPopupPreferenceService.CanSuppressDomain("web.de"));
        Assert.False(NewMailPopupPreferenceService.CanSuppressDomain("mailinator.com"));
        Assert.True(NewMailPopupPreferenceService.CanSuppressDomain("dinamica.tech"));
    }

    [Fact]
    public void ListsAndIndependentReactivation_Persist()
    {
        var preferences = Create();
        preferences.SuppressSender("alice@example.com");
        preferences.SuppressDomain("bob@example.com");
        Assert.Equal(["alice@example.com"], preferences.SuppressedSenders);
        Assert.Equal(["example.com"], preferences.SuppressedDomains);

        preferences.EnableSender("alice@example.com");
        Assert.True(preferences.IsSuppressed("alice@example.com")); // Domain exclusion remains.
        preferences.EnableDomain("example.com");
        Assert.False(Create().IsSuppressed("alice@example.com"));
        Assert.Empty(Create().SuppressedDomains);
    }

    [Fact]
    public void PreviouslySavedSharedDomain_IsIgnored()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "new-mail-popup-preferences.json"),
            "{\"Senders\":[],\"Domains\":[\"gmail.com\",\"web.de\",\"mailinator.com\",\"example.com\"]}");
        var preferences = Create();
        Assert.False(preferences.IsSuppressed("person@gmail.com"));
        Assert.False(preferences.IsSuppressed("person@web.de"));
        Assert.False(preferences.IsSuppressed("person@mailinator.com"));
        Assert.Equal(["example.com"], preferences.SuppressedDomains);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
