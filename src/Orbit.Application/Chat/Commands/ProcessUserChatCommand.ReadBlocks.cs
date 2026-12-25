using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    /// <summary>The card with only the states and the sums that this app reads.</summary>
    internal static object ForClient(object block, AgentClientContext? client, IReadOnlyList<string> flags) => block switch
    {
        DaySummaryCard { Rows: { } rows } card when client?.SupportsHabitListDoneStatus != true => card with { Rows = WithoutDone(rows) },
        HabitListCard card when client?.SupportsHabitListDoneStatus != true => card with { Items = WithoutDone(card.Items) },
        GoalListCard card when flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiGoalProjectionsDisabled) =>
            GoalListCardBuilder.WithoutProjections(card),
        _ => block
    };

    private static List<HabitListCardItem> WithoutDone(IReadOnlyList<HabitListCardItem> items) =>
        [.. items.Select(item => item.Status == HabitListCardBuilder.StatusDone ? item with { Status = HabitListCardBuilder.StatusNone } : item)];

    internal static bool ReadSubtypeEnabled(object block, AgentClientContext? client, bool blockFirst = false) => block switch
    {
        PeriodTotalCard { Metric: "completedHabits" } => client?.SupportsCompletedHabitsMetric == true,
        PeriodComparisonCard { Metric: "completedHabits" } => client?.SupportsCompletedHabitsMetric == true,
        HabitListCard card when client?.SupportsSkippedHabitRows != true
            && card.Items.Any(item => HabitReadMessages.IsSkipped(card, item)) => false,
        HabitListCard card when (!blockFirst || client?.SupportsParts != true) && card.Read is { } read
            && HabitReadMessages.IsMissingMetricsLookup(new("habitList", card, read)) => false,
        HabitListCard { Scope: "date" } => client?.SupportsDatedHabitListCard == true,
        RecordListCard { Kind: "notionTasks" } => ProactiveProposal.Enabled(client),
        RecordListCard { Kind: "habitHistory" } => client?.SupportsHabitHistoryCard == true,
        _ => true
    };

    internal static string ReadFallback(object block, string? language, string? timeZone = null, DateOnly? userToday = null) =>
        new ReadFallbackText(language ?? (block as HabitMonthCard)?.Language, timeZone, userToday).Format(block);

    internal static bool ReadKindEnabled(string kind, AgentClientContext? client, IReadOnlyList<string> flags)
    {
        if (client?.SupportsParts == true && client.PartKinds?.Contains(kind, StringComparer.Ordinal) != true) return false;
        return kind switch
        {
            "habitSuggestions" => SupportsSuggestionBlock(client),
            "habitMonth" => client?.SupportsParts == true
                && client.PartKinds?.Contains(kind, StringComparer.Ordinal) == true
                && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiStatusBlocksDisabled),
            "periodTotal" or "periodComparison" => client?.SupportsParts == true
                && client.PartKinds?.Contains(kind, StringComparer.Ordinal) == true
                && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiPeriodBlocksDisabled),
            "habitList" => client?.SupportsHabitListCard == true,
            "goalList" => client?.SupportsGoalListCard == true,
            "metrics" => client?.SupportsMetricsCard == true && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiPeriodBlocksDisabled),
            "periodInsight" => client?.SupportsPeriodInsightCard == true && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiPeriodBlocksDisabled),
            "daySummary" or "streak" or "calendar" or "gamification" => StatusCardBuilder.IsSupported(kind, client)
                && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiStatusBlocksDisabled),
            "recordList" => client?.SupportsRecordListCard == true && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiRecordListsDisabled),
            "accountRows" => client?.SupportsAccountRowsCard == true && !flags.Contains(Orbit.Application.Common.FeatureFlagKeys.AiAccountRowsDisabled),
            _ => false
        };
    }

    private static bool SupportsSuggestionBlock(AgentClientContext? client) => client?.SupportsParts == true
        && client.PartKinds?.Contains("habitSuggestions", StringComparer.Ordinal) == true;
}
