using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The filter form of <c>bulk_update_habits</c> with one destination for every selected habit. It becomes the per-habit
/// form, so the preview, the stored operation and the save are the ones of <c>items</c>. The shared destination follows
/// <c>issueBatchUpdate</c> of https://github.com/linear/linear/blob/master/packages/sdk/src/schema.graphql, which takes the
/// record ids and one partial record with its parent.
/// </summary>
public static class SharedParentItems
{
    public const string Parent = "parent_habit_id";

    public static AiToolCall Expand(AiToolCall call, IReadOnlyList<Habit> habits, Guid userId)
    {
        if (call.Name != "bulk_update_habits" || call.Args.ValueKind != JsonValueKind.Object
            || BulkItemsArgument.TryGet(call.Name, call.Args, out _))
            return call;
        var arguments = JsonNode.Parse(call.Args.GetRawText())!.AsObject();
        if (arguments[Parent] is not { } parent)
            return call;
        var (filter, error) = BulkHabitToolArguments.ParseRequiredFilter(call.Args);
        if (filter is null || error is not null)
            return call;

        var owned = habits.Where(habit => habit.UserId == userId).ToArray();
        var destination = Guid.TryParse(parent.ToString(), out var parsed) ? parsed : (Guid?)null;
        var selected = BulkHabitSelection.Select(owned, filter).Select(habit => habit.Id)
            .Concat(filter.HabitIds.Where(id => owned.All(habit => habit.Id != id)))
            .Where(id => id != destination);
        var updates = arguments["updates"] as JsonObject;
        var items = new JsonArray();
        foreach (var id in selected)
        {
            items.Add(new JsonObject
            {
                ["habit_id"] = id.ToString(),
                ["updates"] = updates?.DeepClone() ?? new JsonObject(),
                [Parent] = parent.DeepClone()
            });
        }
        foreach (var name in new[] { "filter", "updates", Parent })
            arguments.Remove(name);
        arguments[BulkItemsArgument.Name] = items;
        return call with { Args = JsonSerializer.SerializeToElement(arguments) };
    }
}
