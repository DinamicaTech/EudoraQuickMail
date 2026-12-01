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

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }
}
