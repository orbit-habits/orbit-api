using System.Text.Json;
using Orbit.Application.ApiKeys.Queries;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.ChecklistTemplates.Queries;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Habits.Queries;
using Orbit.Application.Notifications.Queries;
using Orbit.Application.Profile.Queries;
using Orbit.Application.Referrals.Queries;
using Orbit.Application.Tags.Queries;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    private IAiTool CompositionTool(string name, string? kind = null, bool empty = false)
    {
        if (name == "get_daily_summary") return SummaryReadTool();
        var period = new PeriodHabitMetrics(new(Today.AddDays(-6), Today), 3, 2, 1, 7, 100m / 7, 0, 1);
        object payload = name switch
        {
            "query_habits" => new HabitListCard("all", empty ? [] : [new(Guid.NewGuid().ToString(), "Reading", null, 0, false, "none")]),
            "query_goals" => new GoalListCard(empty ? [] : [new(Guid.NewGuid().ToString(), "Reading", 0, 5, "books", null)]),
            "get_habit_metrics" => new HabitMetrics(3, 8, 50, 60, 20, Today, Guid.NewGuid(), "Read") { Period = period },
            "get_period_analytics" => new PeriodAnalyticsResponse(new("positiveLogRecords", "records", 3, period, new("day", [])),
                kind == "periodComparison" ? new("positiveLogRecords", "records", period, period, 3, 3, 0, 0) : null, "revision"),
            "get_habit_history" => new HabitHistoryRead(empty ? 0 : 1, empty ? [] : [new(Guid.NewGuid(), Today, 1, DateTime.UnixEpoch)], "revision"),
            "get_retrospective" => new RetrospectiveResponse("week", Metrics(totalScheduled: 7),
                new("Highlights", "Missed", "Trends", "Suggestion"), true, Today.AddDays(-6), Today),
            "get_calendar_overview" => new CalendarOverviewPayload([], null, []),
            "get_gamification_overview" => new GamificationOverviewPayload(
                new GamificationProfileResponse(120, 3, "Level", "level", 100, 200, 80, 0, 0, [], [],
                    7, 9, Today, true, false, new NextRewardCarrot(4, "Next", 80, null)), null,
                new StreakInfoResponse(7, 9, Today, 1, 2, 3, false, [], 0, 3, 0, 2, true, false, null, 0)),
            "get_notifications" => new GetNotificationsResponse(empty ? [] : [new(Guid.NewGuid(), "Reading", "Read", null, null, false, DateTime.UnixEpoch)], empty ? 0 : 1),
            "list_tags" => empty ? Array.Empty<TagResponse>() : new TagResponse[] { new(Guid.NewGuid(), "Reading", "blue") },
            "get_checklist_templates" => empty ? Array.Empty<ChecklistTemplateResponse>() : new ChecklistTemplateResponse[] { new(Guid.NewGuid(), "Reading", []) },
            "get_api_keys" => empty ? Array.Empty<ApiKeyResponse>() : new ApiKeyResponse[] { new(Guid.NewGuid(), "Reader", "orb_", [], true, null, DateTime.UnixEpoch, null, false) },
            "get_profile" => JsonSerializer.Deserialize<ProfileResponse>("{\"Name\":\"Reader\",\"Email\":\"reader@example.test\",\"Plan\":\"free\",\"LevelTitle\":\"Level\"}")
                ?? throw new InvalidOperationException("Profile fixture is required."),
            "get_subscription_overview" => new SubscriptionOverviewPayload(new("free", false, false, null, null, 0, 10, false, null, null), null, null),
            "get_referral_overview" => new ReferralDashboardResponse("CODE", "https://example.test/r/CODE",
                new("CODE", "https://example.test/r/CODE", 1, 0, 10, "discount", 20)),
            _ => throw new ArgumentException("Unknown composition fixture.", nameof(name))
        };
        return ReadTool(name, new ToolResult(true, Payload: payload));
    }
}
