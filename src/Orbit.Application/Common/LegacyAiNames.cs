namespace Orbit.Application.Common;

/// <summary>
/// The previous name of each renamed flag key and analytics event. The API reads and writes only the new name, and it serves or
/// captures the previous name beside it, because installed releases and saved insights read that exact text until the contract stage.
/// https://docs.gitlab.com/development/database/avoiding_downtime_in_migrations
/// </summary>
public static class LegacyAiNames
{
    private const string NewPrefix = "ai_";
    private const string PreviousPrefix = "astra_";

    /// <summary>Each renamed flag key, keyed by its new name.</summary>
    public static readonly IReadOnlyDictionary<string, string> FlagKeys = Pairs(
        FeatureFlagKeys.AiEvalTrace, FeatureFlagKeys.AiEvalUnmetered, FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiConversationRecording,
        FeatureFlagKeys.AiAskBlocksDisabled, FeatureFlagKeys.AiProactiveEngineDisabled, FeatureFlagKeys.AiCrisisResourcesDisabled,
        FeatureFlagKeys.AiChangePreviewDisabled, FeatureFlagKeys.AiToolStepsDisabled, FeatureFlagKeys.AiPartsDisabled,
        FeatureFlagKeys.AiFollowUpsDisabled, FeatureFlagKeys.AiPeriodBlocksDisabled, FeatureFlagKeys.AiGoalProjectionsDisabled,
        FeatureFlagKeys.AiStatusBlocksDisabled, FeatureFlagKeys.AiRecordListsDisabled, FeatureFlagKeys.AiAccountRowsDisabled);

    /// <summary>Each renamed analytics event, keyed by its new name.</summary>
    public static readonly IReadOnlyDictionary<string, string> Events = Pairs(
        "ai_message_sent", "ai_follow_up_sent", "ai_crisis_resources_shown", "ai_block_issued", "ai_block_answered",
        "ai_answer_composed", "ai_composition_follow_ups", "ai_proactive_item_created", "ai_proactive_item_ended");

    /// <summary>The new key of a previous flag key, or null when the key has no new name.</summary>
    public static string? NewFlagKey(string key) =>
        FlagKeys.FirstOrDefault(pair => string.Equals(pair.Value, key, StringComparison.OrdinalIgnoreCase)).Key;

    private static Dictionary<string, string> Pairs(params string[] names) =>
        names.ToDictionary(name => name, name => PreviousPrefix + name[NewPrefix.Length..], StringComparer.Ordinal);
}
