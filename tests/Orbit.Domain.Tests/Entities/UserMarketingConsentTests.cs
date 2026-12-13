using FluentAssertions;
using Orbit.Domain.Entities;

namespace Orbit.Domain.Tests.Entities;

public class UserMarketingConsentTests
{
    private static User CreateUser() => User.Create("Alex", "alex@example.com").Value;

    [Fact]
    public void NewUser_HasNullConsent()
    {
        var user = CreateUser();

        user.MarketingEmailConsent.Should().BeNull();
        user.MarketingConsentUpdatedAtUtc.Should().BeNull();
    }

    [Fact]
    public void SetMarketingConsent_OptIn_SetsValueAndTimestamp()
    {
        var user = CreateUser();
        var before = DateTime.UtcNow;

        user.SetMarketingConsent(true);

        var after = DateTime.UtcNow;
        user.MarketingEmailConsent.Should().BeTrue();
        user.MarketingConsentUpdatedAtUtc.Should().NotBeNull();
        user.MarketingConsentUpdatedAtUtc!.Value.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public void SetMarketingConsent_OptOut_SetsFalseAndTimestamp()
    {
        var user = CreateUser();

        user.SetMarketingConsent(false);

        user.MarketingEmailConsent.Should().BeFalse();
        user.MarketingConsentUpdatedAtUtc.Should().NotBeNull();
    }
}
