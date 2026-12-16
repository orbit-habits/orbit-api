using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    /// <summary>
    /// A tapped offer carries the id of its habit, so no write of that turn reaches another habit with the same title.
    /// The server moves such a target to the offered id before a guard or a tool reads the call. The action follows the
    /// data of the button and not its label:
    /// https://learn.microsoft.com/en-us/microsoftteams/platform/task-modules-and-cards/cards/cards-actions
    /// </summary>
    private AiResponse HoldToOfferedHabit(AiResponse response, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (!response.HasToolCalls || request.SelectedOffer?.Action.EntityId is not { } offered
            || results.AllHabits.FirstOrDefault(habit => habit.Id == offered && habit.UserId == request.UserId) is not { } target)
            return response;
        var title = HabitNameMatcher.TitleKey(target.Title);
        var twins = results.AllHabits.Where(habit => habit.Id != offered && HabitNameMatcher.TitleKey(habit.Title) == title)
            .Select(habit => habit.Id).ToHashSet();
        if (twins.Count == 0)
            return response;
        return response with
        {
            ToolCalls = [.. response.ToolCalls!.Select(call => ai.ToolRegistry.GetTool(call.Name) is { IsReadOnly: false }
                ? call with { Args = OfferedHabitArgs(call, offered, twins, results) }
                : call)]
        };
    }

    /// <summary>
    /// A filter that selects a same-titled habit becomes the list of the habits that it selects, so that the move to the
    /// offered id also covers a filter by search, tag or whole set.
    /// </summary>
    private static JsonElement OfferedHabitArgs(AiToolCall call, Guid offered, IReadOnlySet<Guid> twins,
        ToolExecutionAccumulator results)
    {
        if (JsonNode.Parse(call.Args.GetRawText()) is not JsonObject args)
            return call.Args;
        if (args["filter"] is JsonObject filter)
        {
            var selected = EffectiveWriteTargetIds(call, results).ToArray();
            if (selected.Any(twins.Contains))
            {
                var listed = new JsonObject { ["habit_ids"] = new JsonArray([.. selected.Select(id => JsonValue.Create(id.ToString()))]) };
                if (filter["is_completed"] is { } completed)
                    listed["is_completed"] = completed.DeepClone();
                args["filter"] = listed;
            }
        }
        MoveTargets(args, offered, twins);
        return JsonSerializer.SerializeToElement(args);
    }

    /// <summary>
    /// Reads only the arguments that name the records of a write. A list that already holds the offered habit drops the
    /// same-titled entry, so the list names the offered habit once.
    /// </summary>
    private static void MoveTargets(JsonObject args, Guid offered, IReadOnlySet<Guid> twins)
    {
        if (TargetId(args["habit_id"]) is { } single && twins.Contains(single))
            args["habit_id"] = offered.ToString();
        if (args["filter"] is JsonObject filter)
            MoveTargets(filter, offered, twins);
        foreach (var name in new[] { "habit_ids", "items", BulkItemsArgument.StoredName })
        {
            if (args[name] is not JsonArray entries)
                continue;
            var holdsOffered = entries.Any(entry => TargetId(entry) == offered);
            foreach (var entry in entries.Where(entry => TargetId(entry) is { } id && twins.Contains(id)).ToArray())
            {
                var index = entries.IndexOf(entry);
                if (holdsOffered)
                    entries.RemoveAt(index);
                else if (entry is JsonObject item)
                    item["habit_id"] = offered.ToString();
                else
                    entries[index] = JsonValue.Create(offered.ToString());
                holdsOffered = true;
            }
        }
    }

    private static Guid? TargetId(JsonNode? node) =>
        (node is JsonObject item ? item["habit_id"] : node) is JsonValue value && value.TryGetValue<string>(out var text)
        && Guid.TryParse(text, out var id) ? id : null;
}
