using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// Splits the chat tools into a core set that every request declares in full and groups that the provider loads on
/// demand. A request that declared all tools carried about 37,500 tokens of declarations on each model round.
/// </summary>
public static class ChatToolNamespaces
{
    /// <summary>
    /// The tools of the requests that most turns make: read the habits and the goals, log, skip, create or change one
    /// habit, ask, and revise a preview. A tool in this set is never loaded on demand. The <c>ai_change_plan</c> path declares
    /// the kind of a write in place of its single form (<see cref="ChangeKinds.KindOf"/>), so the kind of each core tool is
    /// core too: a model that does not see the create tool sends an edit of a habit that does not exist.
    /// </summary>
    public static readonly IReadOnlySet<string> Core = new HashSet<string>(StringComparer.Ordinal)
    {
        "ask", "create_habit", "bulk_create_habits", "delete_habit", "bulk_delete_habits", "describe_feature", "get_daily_summary",
        "log_habit", "bulk_log_habits", "query_goals", "query_habits", "revise_pending_changes", "skip_habit", "bulk_skip_habits",
        "suggest_habits", "update_habit", PlanToolDeclaration.Name
    };

    private static readonly (string Name, string Description, string[] Tools)[] Groups =
    [
        ("habit_bulk_changes", "Update or reschedule many habits in one request.",
            ["bulk_reschedule_habits", "bulk_update_habit_emojis", "bulk_update_habits"]),
        ("habit_organization", "Sub-habits, checklists, order, parents, copies, restoring, tags and goal links of habits.",
            ["assign_tags", "create_sub_habit", "duplicate_habit", "link_goals_to_habit", "link_habits_to_goal", "move_habit",
                "move_habit_parent", "reorder_habits", "restore_habits", "update_checklist"]),
        ("habit_history", "Undo a log or a skip, and read the history, the metrics, the month view and the ranking of habits.",
            ["get_habit_history", "get_habit_metrics", "get_habit_month", "get_habit_ranking", "undo_skip_habit", "unlog_habit"]),
        ("goals", "Create, update, track, review, reorder or delete goals.",
            ["create_goal", "delete_goal", "reorder_goals", "review_goals", "update_goal", "update_goal_progress", "update_goal_status"]),
        ("tags_and_templates", "List, create, rename, delete or restore tags and checklist templates.",
            ["create_checklist_template", "create_tag", "delete_checklist_template", "delete_tag", "get_checklist_templates",
                "list_tags", "restore_tags", "update_checklist_template", "update_tag"]),
        ("insights", "Period analytics, retrospective, calendar overview, gamification and breaking a habit into steps.",
            ["get_calendar_overview", "get_gamification_overview", "get_period_analytics", "get_retrospective", "suggest_breakdown"]),
        ("account_settings", "Profile, preferences, notifications, subscription, referral, support and account management.",
            ["delete_notifications", "get_notifications", "get_profile", "get_referral_code", "get_referral_overview",
                "get_subscription_overview", "manage_account", "manage_subscription", "send_support_request", "set_ai_summary",
                "set_proactive_astra", "update_notifications", "update_profile_preferences"]),
        ("integrations", "API keys, calendar sync and Notion tasks.",
            ["get_api_keys", "get_notion_tasks", "manage_api_keys", "manage_calendar_sync"])
    ];

    /// <summary>The name of the group of a tool, or null for a core tool or a tool that no group names.</summary>
    public static string? GroupOf(string toolName) =>
        Groups.FirstOrDefault(group => group.Tools.Contains(toolName, StringComparer.Ordinal)).Name;

    /// <summary>
    /// The groups that hold the tools of <paramref name="toolNames"/>. The description of a group names its tools, so the
    /// model sees the exact tool names that it plans with before the provider loads their declarations.
    /// </summary>
    public static IReadOnlyList<AiToolNamespace> For(IEnumerable<string> toolNames)
    {
        var declared = toolNames.ToHashSet(StringComparer.Ordinal);
        return Groups
            .Select(group => (group.Name, group.Description, Tools: group.Tools.Where(declared.Contains).Order(StringComparer.Ordinal).ToArray()))
            .Where(group => group.Tools.Length > 0)
            .Select(group => new AiToolNamespace(group.Name, group.Description + " Tools: " + string.Join(", ", group.Tools) + ".", group.Tools))
            .ToArray();
    }
}
