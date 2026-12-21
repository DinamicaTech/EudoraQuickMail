using QuickMail.Services;
using Xunit;

namespace QuickMail.Tests;

public sealed class QuickMoveRuleSenderCriterionTests
{
    [Theory]
    [InlineData("Club <club@dinamica.tech>", "@dinamica.tech")]
    [InlineData("Alice <Alice@gmail.com>", "alice@gmail.com")]
    [InlineData("Person <person@web.de>", "person@web.de")]
    [InlineData("person@mailinator.com", "person@mailinator.com")]
    [InlineData("person@sub.10minutemail.com", "person@sub.10minutemail.com")]
    public void AutomaticMoveRule_UsesDomainOnlyForOrganizationMail(string sender, string expected) =>
        Assert.Equal(expected, QuickMoveRuleSenderCriterion.From(sender));

    [Fact]
    public void AutomaticMoveRule_RejectsMissingAddress() =>
        Assert.Equal(string.Empty, QuickMoveRuleSenderCriterion.From("Unknown sender"));
}
