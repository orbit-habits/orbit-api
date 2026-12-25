using System.Globalization;
using Orbit.Application.Profile.Queries;
using Orbit.Application.Referrals.Queries;

namespace Orbit.Application.Chat;

public record AccountRow(string Key, string? Value, string ValueType);

public record AccountRowsCard(
    string Kind, IReadOnlyList<AccountRow> Rows,
    string? ReferralCode = null, string? ReferralLink = null,
    string SurfaceId = "profile",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null,
    string? AiMessagesPeriod = null,
    DateTime? AiMessagesResetsAt = null) : ReadBlockCard;

public static class AccountRowsCardBuilder
{
    public static AccountRowsCard Profile(ProfileResponse profile) =>
        new("profile",
        [
            new("name", profile.Name, "text"),
            new("email", profile.Email, "text"),
            new("language", profile.Language, "enum"),
            new("timeZone", profile.TimeZone, "text"),
            new("weekStartDay", profile.WeekStartDay.ToString(CultureInfo.InvariantCulture), "enum"),
            new("themePreference", profile.ThemePreference, "enum"),
            new("aiSummary", profile.AiSummaryEnabled.ToString().ToLowerInvariant(), "boolean")
        ]);

    public static AccountRowsCard Referral(ReferralDashboardResponse dashboard) =>
        new("referral",
        [
            new("successfulReferrals", dashboard.Stats.SuccessfulReferrals.ToString(CultureInfo.InvariantCulture), "count"),
            new("pendingReferrals", dashboard.Stats.PendingReferrals.ToString(CultureInfo.InvariantCulture), "count"),
            new("maxReferrals", dashboard.Stats.MaxReferrals.ToString(CultureInfo.InvariantCulture), "count"),
            new("rewardType", dashboard.Stats.RewardType, "enum"),
            new("discountPercent", dashboard.Stats.DiscountPercent.ToString(CultureInfo.InvariantCulture), "count")
        ], dashboard.Code, dashboard.Link);

    public static AccountRowsCard? Plan(Orbit.Application.Chat.Tools.Implementations.SubscriptionOverviewPayload payload) =>
        payload.Status is not { } status ? null : new("plan",
        [
            new("plan", status.Plan == "free" ? "Free" : "Pro", "enum"),
            new("trialEnd", Iso(status.TrialEndsAt), "date"),
            new("planExpiry", Iso(status.PlanExpiresAt), "date"),
            new("interval", status.SubscriptionInterval, "enum"),
            new("source", status.Source, "enum"),
            new("lifetime", status.IsLifetimePro.ToString().ToLowerInvariant(), "boolean"),
            new("astraAllowance", $"{status.AiMessagesUsed}/{status.AiMessagesLimit}", "count")
        ], AiMessagesPeriod: status.AiMessagesPeriod, AiMessagesResetsAt: status.AiMessagesResetsAt);

    private static string? Iso(DateTime? date) => date?.ToString("O", CultureInfo.InvariantCulture);
}
