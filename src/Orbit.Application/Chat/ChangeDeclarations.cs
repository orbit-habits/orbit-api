using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The model-facing declarations of the typed change list and the reader of the change list in a model response.
/// </summary>
public static class ChangeDeclarations
{
    public const string PlanTitleArgument = "plan_title";
    public const string ActionsArgument = "request_actions";
    public const string PlacesArgument = "same_title_places";
    public const string KeptPlacesArgument = "same_title_kept_places";
    public const string DeleteCountsArgument = "delete_counts";
    public const string OtherAction = "other";

    private static readonly string[] Actions = ["create", "delete", "edit", "log", "skip", OtherAction];

    private static readonly HashSet<string> PlacedKinds = new(StringComparer.Ordinal)
    {
        "bulk_delete_habits", "bulk_update_habits", "bulk_update_habit_emojis", "update_habit"
    };

    /// <summary>
    /// The rule that both the <c>ask</c> declaration and the short prompt hold, because a model reads a tool description
    /// to decide whether to call that tool:
    /// https://platform.claude.com/docs/en/agents-and-tools/tool-use/define-tools
    /// </summary>
    public const string ClearRequestRule = "A create or rename request that names what to create or rename is complete: write the change with no question. "
        + "A new habit needs only its title: each other value is the stated one or the default, and the preview is a proposal that the person can edit or reject. "
        + "A request that holds the title and its days or its frequency goes to the preview: never ask a yes or no question that repeats what the person wrote. "
        + "An activity that no habit holds is a new habit: never ask which existing habit it means, and never change another habit for it. "
        + "Only a title that two or more records share, two or more parents that fit a new habit, or a missing_field error can still need a question.";

    /// <summary>
    /// The declaration of each change kind states which calls make a valid response:
    /// https://developers.openai.com/api/docs/guides/function-calling#best-practices-for-defining-functions
    /// </summary>
    private const string ActionsDescription = "Every action of the request, the same list on each call. "
        + "Send in this response a change call for each listed action: delete and edit need a delete call and an edit call here, never one now and one later. "
        + "delete removes a whole record. edit changes a stored record, also a rename, a move, a link or an undo. log and skip record a day. other is any action that is none of these. "
        + "Leave out only an action that needs a result of this response first.";

    private const string PlacesDescription = "When this call changes some of the habits that share one title: the place of each one, the n of its (n of N) label in the habit index, such as [5, 6] for the last 2 of 6. Null in each other case.";

    private const string KeptPlacesDescription = "When the person names the same-title habits that stay: the place of each one that stays, such as [1, 2, 3, 4] for keep the first 4 of 6. The server deletes the other places. Null in each other case.";

    private const string DeleteCountsDescription = "For each title that two or more habits share and of which this call deletes any habit, also all of them: the title, how many of its habits the person asks to delete, and the words of the person that give that number, copied exactly from one of the person's messages, such as {\"title\": \"Water\", \"count\": 4, \"words\": \"delete the first 2 and the last 2\"}. "
        + "The server deletes no more habits of that title than the count. When the messages do not make the number certain, ask the person instead of this call. Null when each habit that the call deletes is the only habit of its title.";

    private const string PlanTitleDescription = "A title of at most 40 characters for the plan of this request, in the person's language, when the request holds two or more changes. Null for one change.";

    private const string SharedInstruction = "The server prepares every change of one response as one unit and saves nothing before the person's approval. "
        + "When a change has an error, the server prepares nothing and returns the error list: each error names the change id, the argument path, a code, a message and, where the server knows them, the allowed values or the candidate records. Correct every listed error and send the whole change list again in this turn, also the changes that had no error. "
        + "A change that names a record of an ask in the same response waits for the answer and returns waits_for_answer; send it again after the answer. "
        + "One response holds at most 3 previews: all changes that can share one preview count as one. "
        + "For many records of one kind, send one call of that kind with all records in items, habit_ids or a filter, never one call for each record. A skip uses bulk_skip_habits, never a log. "
        + "When a create change returns missing_field, ask for that field with draft_call_id set to the change id and missing_field set to the error path. "
        + "If a change returns HABIT_LIMIT_REACHED, explain the returned limit in the person's language. It applies to every plan; do not propose upgrading, deleting data or bypassing it. "
        + "Corrections to an earlier preview still use revise_pending_changes and preserve all unrelated fields and items.";

    /// <summary>The prompt instruction of the change kinds, in place of <c>present_plan</c> and the write directive of the old path.</summary>
    public static string Instruction() => "Send every account change of the request in one response: one call of its kind for each change. "
        + "A request with two kinds of change, such as to delete some records and rename the others, needs the call of each kind in that same response. Never send one kind and leave the other for after the approval. "
        + "The request is the whole conversation: a change that an earlier message asked for and no preview holds yet belongs in this response, also when the last message names only part of it. "
        + "Put each record in one change only: a record that you delete is in no update. Name the records that stay by their IDs, never by a filter that also matches a deleted record. "
        + $"When the response holds two or more changes, set {PlanTitleArgument} on one of them. Set {TerminalWriteDirective.CompleteArgument} to true on every change of a response that covers the entire request with every kind of change that it needs, and false when a read or a dependent change is still needed. "
        + SharedInstruction;

    /// <summary>The <c>plan_title</c> argument that each declaration of a change adds.</summary>
    public static JsonObject PlanTitleSchema() => new()
    {
        ["type"] = "string",
        ["description"] = PlanTitleDescription
    };

    /// <summary>
    /// Adds the arguments of the change list to the schema of one change kind: <c>plan_title</c>, the required
    /// <c>request_actions</c> and, for a kind that selects habits to delete or edit, <c>same_title_places</c>. A required
    /// field of a strict schema is always in the model call, so the server can check it:
    /// https://developers.openai.com/api/docs/guides/structured-outputs
    /// </summary>
    public static object WithListArguments(string kind, object schema)
    {
        var root = JsonSerializer.SerializeToNode(schema)!.AsObject();
        root["properties"] ??= new JsonObject();
        root["required"] ??= new JsonArray();
        var properties = root["properties"]!.AsObject();
        properties[PlanTitleArgument] = PlanTitleSchema();
        properties[ActionsArgument] = new JsonObject
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string", ["enum"] = JsonSerializer.SerializeToNode(Actions) },
            ["description"] = ActionsDescription
        };
        root["required"]!.AsArray().Add(ActionsArgument);
        if (PlacedKinds.Contains(kind))
        {
            properties[PlacesArgument] = new JsonObject
            {
                ["type"] = new JsonArray("array", "null"),
                ["items"] = new JsonObject { ["type"] = "integer" },
                ["description"] = PlacesDescription
            };
            root["required"]!.AsArray().Add(PlacesArgument);
        }
        if (kind == "bulk_delete_habits")
        {
            properties[KeptPlacesArgument] = new JsonObject
            {
                ["type"] = new JsonArray("array", "null"),
                ["items"] = new JsonObject { ["type"] = "integer" },
                ["description"] = KeptPlacesDescription
            };
            root["required"]!.AsArray().Add(KeptPlacesArgument);
            properties[DeleteCountsArgument] = DeleteCountsSchema();
            root["required"]!.AsArray().Add(DeleteCountsArgument);
        }
        ChatToolControlOrder.Apply(root);
        return root;
    }

    /// <summary>
    /// The <c>delete_counts</c> argument: the model states the number and quotes the words of the person, and the server
    /// checks the selection against that statement. A strict schema keeps each field in the call:
    /// https://developers.openai.com/api/docs/guides/structured-outputs
    /// </summary>
    private static JsonObject DeleteCountsSchema() => new()
    {
        ["type"] = new JsonArray("array", "null"),
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = new JsonObject { ["type"] = "string" },
                ["count"] = new JsonObject { ["type"] = "integer" },
                ["words"] = new JsonObject { ["type"] = "string" }
            },
            ["required"] = new JsonArray("title", "count", "words"),
            ["additionalProperties"] = false
        },
        ["description"] = DeleteCountsDescription
    };

    /// <summary>
    /// True when a change of <paramref name="kind"/> is a change of the action <paramref name="action"/>. A
    /// <c>manage_</c> kind holds more than one action, so it is each of them.
    /// </summary>
    public static bool HoldsAction(string kind, string action) => ChangeKinds.KindOf(kind) switch
    {
        var name when name.StartsWith("manage_", StringComparison.Ordinal) => true,
        "bulk_log_habits" => action == "log",
        "update_goal_progress" => action is "log" or "edit",
        "bulk_skip_habits" => action == "skip",
        "bulk_create_habits" or "duplicate_habit" => action == "create",
        "get_referral_code" => action is "create" or OtherAction,
        "bulk_delete_habits" => action == "delete",
        "send_support_request" => action == OtherAction,
        "update_notifications" => action is "edit" or OtherAction,
        var name when name.StartsWith("create_", StringComparison.Ordinal) => action == "create",
        var name when name.StartsWith("delete_", StringComparison.Ordinal) => action == "delete",
        _ => action == "edit"
    };

    /// <summary>True when the two change kinds are changes of one action.</summary>
    public static bool SharesAction(string kind, string other) =>
        Actions.Any(action => HoldsAction(kind, action) && HoldsAction(other, action));

    /// <summary>True when <paramref name="call"/> is a call of a change kind.</summary>
    public static bool IsChangeCall(AiToolCall call, AiToolRegistry registry) =>
        registry.GetTool(call.Name) is { } tool && ChangeKinds.IsKind(tool);

    /// <summary>The change of one change call: a kind call is one change with the id of the call.</summary>
    public static IReadOnlyList<ProposedChange> Read(AiToolCall call) =>
        [new ProposedChange(call.Id, call.Name, Without(call.Args, PlanTitleArgument, ActionsArgument, PlacesArgument, KeptPlacesArgument, DeleteCountsArgument),
            [.. ArrayOf(call.Args, ActionsArgument).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)],
            [.. PlacesOf(call.Args, PlacesArgument)], [.. PlacesOf(call.Args, KeptPlacesArgument)],
            [.. ArrayOf(call.Args, DeleteCountsArgument).Select(DeleteCountOf).OfType<StatedDeleteCount>()])];

    private static StatedDeleteCount? DeleteCountOf(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String
        && item.TryGetProperty("count", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var number)
        && item.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.String
            ? new StatedDeleteCount(title.GetString()!, number, words.GetString()!)
            : null;

    private static IEnumerable<int> PlacesOf(JsonElement args, string property) =>
        ArrayOf(args, property).Where(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out _)).Select(item => item.GetInt32());

    /// <summary>The first plan title of the change calls of one response.</summary>
    public static string? PlanTitle(IEnumerable<AiToolCall> calls) => calls
        .Select(call => call.Args.ValueKind == JsonValueKind.Object && call.Args.TryGetProperty(PlanTitleArgument, out var title)
            && title.ValueKind == JsonValueKind.String ? title.GetString()?.Trim() : null)
        .FirstOrDefault(title => !string.IsNullOrWhiteSpace(title));

    private static IEnumerable<JsonElement> ArrayOf(JsonElement args, string property) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];

    private static JsonElement Without(JsonElement args, params string[] properties)
    {
        if (args.ValueKind != JsonValueKind.Object || !properties.Any(property => args.TryGetProperty(property, out _))) return args;
        var node = JsonNode.Parse(args.GetRawText())!.AsObject();
        foreach (var property in properties) node.Remove(property);
        return JsonSerializer.SerializeToElement(node);
    }
}
