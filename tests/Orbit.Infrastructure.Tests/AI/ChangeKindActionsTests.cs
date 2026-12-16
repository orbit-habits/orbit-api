using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>
/// Each change kind of the chat registry holds every action that the <c>request_actions</c> description and the tool
/// description let the model declare for it, and holds no unlisted action (class <c>kind-action-matches-actions-description</c>).
/// </summary>
public sealed class ChangeKindActionsTests
{
    private sealed record KindActionRow(string Kind, string[] Actions, string DescriptionWord);

    private sealed class UnlistedWriteTool(string name) : IAiTool
    {
        public string Name => name;
        public string Description => name;
        public object GetParameterSchema() => new { type = "object" };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
            Task.FromResult(new ToolResult(true));
    }

    private static readonly string[] AllActions =
        ["create", "delete", "edit", "log", "skip", ChangeDeclarations.OtherAction];

    private static readonly string[] MergedSingleForms =
        ["create_habit", "create_sub_habit", "delete_habit", "log_habit", "skip_habit"];

    private static readonly KindActionRow[] Rows =
    [
        new("assign_tags", ["edit"], "edit changes a stored record"),
        new("restore_tags", ["edit"], "an undo"),
        new("bulk_create_habits", ["create"], "create"),
        new("bulk_delete_habits", ["delete"], "delete removes a whole record"),
        new("bulk_log_habits", ["log"], "log and skip record a day"),
        new("bulk_reschedule_habits", ["edit"], "edit changes a stored record"),
        new("bulk_skip_habits", ["skip"], "log and skip record a day"),
        new("bulk_update_habit_emojis", ["edit"], "edit changes a stored record"),
        new("bulk_update_habits", ["edit"], "edit changes a stored record, also a rename"),
        new("create_checklist_template", ["create"], "create"),
        new("create_goal", ["create"], "create"),
        new("create_tag", ["create"], "create"),
        new("delete_checklist_template", ["delete"], "delete removes a whole record"),
        new("delete_goal", ["delete"], "delete removes a whole record"),
        new("delete_notifications", ["delete"], "delete removes a whole record"),
        new("delete_tag", ["delete"], "delete removes a whole record"),
        new("duplicate_habit", ["create"], "create"),
        new("get_referral_code", ["create", ChangeDeclarations.OtherAction], "Get or create; other is any action that is none of these"),
        new("link_goals_to_habit", ["edit"], "a link"),
        new("link_habits_to_goal", ["edit"], "a link"),
        new("manage_account", AllActions, "manage_ multi-action kind"),
        new("manage_api_keys", AllActions, "manage_ multi-action kind"),
        new("manage_calendar_sync", AllActions, "manage_ multi-action kind"),
        new("manage_subscription", AllActions, "manage_ multi-action kind"),
        new("move_habit", ["edit"], "a move"),
        new("move_habit_parent", ["edit"], "a move"),
        new("reorder_goals", ["edit"], "edit changes a stored record"),
        new("reorder_habits", ["edit"], "edit changes a stored record"),
        new("restore_habits", ["edit"], "an undo"),
        new("send_support_request", [ChangeDeclarations.OtherAction], "other is any action that is none of these"),
        new("set_ai_summary", ["edit"], "edit changes a stored record"),
        new("set_proactive_astra", ["edit"], "edit changes a stored record"),
        new("undo_skip_habit", ["edit"], "an undo"),
        new("unlog_habit", ["edit"], "an undo"),
        new("update_checklist", ["edit"], "edit changes a stored record"),
        new("update_checklist_template", ["edit"], "edit changes a stored record"),
        new("update_goal", ["edit"], "edit changes a stored record"),
        new("update_goal_progress", ["log", "edit"], "log and skip record a day; edit changes a stored record"),
        new("update_goal_status", ["edit"], "edit changes a stored record"),
        new("update_habit", ["edit"], "edit changes a stored record"),
        new("update_notifications", ["edit", ChangeDeclarations.OtherAction], "edit changes a stored record; other is any action that is none of these"),
        new("update_profile_preferences", ["edit"], "edit changes a stored record"),
        new("update_tag", ["edit"], "edit changes a stored record")
    ];

    [Fact]
    public void EachChangeKind_HoldsEveryDeclaredAction()
    {
        AssertRegistryCovered(RealRegistry(), Rows);
        AssertKindsHoldTheirActions(ChangeDeclarations.HoldsAction);
    }

    [Fact]
    public void ActionsDescription_PinsTheWordsThatDecideTheTable()
    {
        var requestActions = RequestActionsSchema();
        var declared = requestActions["items"]!["enum"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();

        declared.Should().Equal(AllActions);
        AssertActionsDescriptionPinned(requestActions["description"]!.GetValue<string>());
    }

    [Fact]
    public void Guard_FailsOnThePr1303BaseArmAndNamesUpdateGoalProgressAndEdit()
    {
        var check = () => AssertKindsHoldTheirActions(HoldsActionAt7f01602);

        check.Should().Throw<Exception>().WithMessage("*update_goal_progress*edit*");
    }

    [Fact]
    public void Guard_FailsWhenARegistryKindHasNoTableRow()
    {
        var registry = new AiToolRegistry([.. StrictChatToolSchemaTests.AllTools(), new UnlistedWriteTool("unlisted_write_kind")]);
        var check = () => AssertRegistryCovered(registry, Rows);

        check.Should().Throw<Exception>().WithMessage("*unlisted_write_kind*");
    }

    [Fact]
    public void Guard_FailsWhenActionsDescriptionDropsPinnedWords()
    {
        var edited = RequestActionsSchema()["description"]!.GetValue<string>()
            .Replace("a rename, a move, a link or an undo", "a rename", StringComparison.Ordinal);
        var check = () => AssertActionsDescriptionPinned(edited);

        check.Should().Throw<Exception>();
    }

    private static AiToolRegistry RealRegistry() => new(StrictChatToolSchemaTests.AllTools());

    private static JsonObject RequestActionsSchema()
    {
        var schema = (JsonObject)ChangeDeclarations.WithListArguments("bulk_delete_habits", new { type = "object" });
        return schema["properties"]![ChangeDeclarations.ActionsArgument]!.AsObject();
    }

    private static void AssertActionsDescriptionPinned(string description) =>
        description.Should().ContainAll(
            "delete removes",
            "edit changes a stored record",
            "a rename, a move, a link or an undo",
            "log and skip record a day",
            "other is any action that is none of these");

    private static void AssertRegistryCovered(AiToolRegistry registry, IReadOnlyList<KindActionRow> rows)
    {
        var actualKinds = ChangeKinds.All(registry).Select(tool => tool.Name).ToArray();
        var rowKinds = rows.Select(row => row.Kind).ToArray();
        var missing = actualKinds.Except(rowKinds, StringComparer.Ordinal).ToArray();
        var extra = rowKinds.Except(actualKinds, StringComparer.Ordinal).ToArray();

        missing.Should().BeEmpty($"every change kind needs a row in {nameof(ChangeKindActionsTests)}: {string.Join(", ", missing)}");
        extra.Should().BeEmpty($"stale change kind rows: {string.Join(", ", extra)}");
        rowKinds.Should().OnlyHaveUniqueItems();

        var singleForms = registry.GetAll()
            .Where(tool => !tool.IsReadOnly && tool is not IMcpOnlyAiTool && !ChangeKinds.IsKind(tool))
            .Select(tool => tool.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        singleForms.Should().Equal(MergedSingleForms);
        foreach (var single in singleForms)
            rowKinds.Should().Contain(ChangeKinds.KindOf(single));
    }

    private static void AssertKindsHoldTheirActions(Func<string, string, bool> holds)
    {
        var byKind = Rows.ToDictionary(row => row.Kind, StringComparer.Ordinal);
        var entries = Rows.Select(row => (Name: row.Kind, Row: row))
            .Concat(MergedSingleForms.Select(single => (Name: single, Row: byKind[ChangeKinds.KindOf(single)])));
        var mismatches = new List<string>();
        foreach (var (name, row) in entries)
        {
            foreach (var action in AllActions)
            {
                var expected = row.Actions.Contains(action, StringComparer.Ordinal);
                var actual = holds(name, action);
                if (expected && !actual)
                    mismatches.Add($"{name} lacks action '{action}' ({row.DescriptionWord})");
                else if (!expected && actual)
                    mismatches.Add($"{name} holds unlisted action '{action}'");
            }
        }
        mismatches.Should().BeEmpty(string.Join("; ", mismatches));
    }

    private static bool HoldsActionAt7f01602(string kind, string action) => ChangeKinds.KindOf(kind) switch
    {
        var name when name.StartsWith("manage_", StringComparison.Ordinal) => true,
        "bulk_log_habits" or "update_goal_progress" => action == "log",
        "bulk_skip_habits" => action == "skip",
        "bulk_create_habits" or "duplicate_habit" => action == "create",
        "bulk_delete_habits" => action == "delete",
        var name when name.StartsWith("create_", StringComparison.Ordinal) => action == "create",
        var name when name.StartsWith("delete_", StringComparison.Ordinal) => action == "delete",
        _ => action == "edit"
    };
}
