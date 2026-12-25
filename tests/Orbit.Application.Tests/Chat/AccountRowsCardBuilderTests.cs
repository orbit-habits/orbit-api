using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Referrals.Queries;

namespace Orbit.Application.Tests.Chat;

public class AccountRowsCardBuilderTests
{
    [Fact]
    public void Referral_UsesDashboardCodeAndStats()
    {
        var stats = new ReferralStatsResponse("other", "https://example.test/other", 3, 2, 10, "discount", 20);
        var dashboard = new ReferralDashboardResponse("CODE123", "https://example.test/r/CODE123", stats);

        var card = AccountRowsCardBuilder.Referral(dashboard);

        card.ReferralCode.Should().Be(dashboard.Code);
        card.ReferralLink.Should().Be(dashboard.Link);
        card.Rows.Single(row => row.Key == "successfulReferrals").Value.Should().Be("3");
    }

    [Fact]
    public void Plan_FreePlanHoldsNoBillingOrUpgradeFields()
    {
        var card = AccountRowsCardBuilder.Plan(new Orbit.Application.Chat.Tools.Implementations.SubscriptionOverviewPayload(
            new Orbit.Application.Subscriptions.SubscriptionStatusResponse("free", false, false, null, null, 1, 10, false, null, null),
            new { price = 10 }, new { plans = new[] { "yearly" } }))!;

        card.Rows.Single(row => row.Key == "plan").Value.Should().Be("Free");
        System.Text.Json.JsonSerializer.Serialize(card, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
            .ToLowerInvariant().Should().NotContain("price").And.NotContain("plans")
            .And.NotContain("checkout").And.NotContain("portal").And.NotContain("upgrade");
    }
}
