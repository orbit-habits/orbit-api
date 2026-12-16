using System.Text.Json;
using MediatR;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Chat.Tools.Implementations;

public class UpdateChecklistTool(
    IMediator mediator,
    IGenericRepository<Habit> habitRepository) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "update_checklist";

    public string Description =>
        "Update an owned habit's checklist. To add a starting step or another item, send only item_to_add; the server appends it unchecked and preserves every stored item, its text, order and checked state. "
        + "Use checklist_items for a full replacement instead. A full list that adds items must preserve the existing list as an unchanged prefix. Never send both fields.";

    public object GetParameterSchema()
    {
        var habitId = new { type = JsonSchemaTypes.String };
        var checklistItems = new
        {
            type = JsonSchemaTypes.Array,
            description = "Full desired list for replacement. If adding items, preserve all existing items unchanged and in order. Omit when using item_to_add.",
            items = new
            {
                type = JsonSchemaTypes.Object,
                properties = new
                {
                    text = new { type = JsonSchemaTypes.String },
                    is_checked = new { type = JsonSchemaTypes.Boolean, description = "Default: false." }
                },
                required = new[] { "text" }
            }
        };
        return new
        {
            type = JsonSchemaTypes.Object,
            properties = new
            {
                habit_id = habitId,
                item_to_add = new { type = JsonSchemaTypes.String, description = "One item to append unchecked. Omit checklist_items; the server keeps all stored items unchanged." },
                checklist_items = checklistItems,
                items = HabitItemsArgument.Schema(
                    new Dictionary<string, object>
                    {
                        ["habit_id"] = habitId,
                        ["item_to_add"] = new { type = JsonSchemaTypes.String, description = "One item to append unchecked to this habit. Omit checklist_items." },
                        ["checklist_items"] = new { type = JsonSchemaTypes.Array, items = checklistItems.items }
                    },
                    "habit_id")
            },
            required = Array.Empty<string>()
        };
    }

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HabitItemsArgument.Has(args))
            return await ExecuteItemsAsync(args, userId, ct, checkOnly);

        if (!args.TryGetProperty("habit_id", out var habitIdEl) ||
            !Guid.TryParse(habitIdEl.GetString(), out var habitId))
            return new ToolResult(false, Error: "habit_id is required and must be a valid GUID.");

        var hasAppend = args.TryGetProperty("item_to_add", out var append);
        var hasItems = args.TryGetProperty("checklist_items", out var itemsEl);
        if (hasAppend && hasItems)
            return new ToolResult(false, Error: "Send item_to_add or checklist_items, never both.");
        if (hasAppend && append.ValueKind != JsonValueKind.String)
            return new ToolResult(false, Error: "item_to_add must be a string.");
        if (!hasAppend && (!hasItems || itemsEl.ValueKind != JsonValueKind.Array))
            return new ToolResult(false, Error: "checklist_items is required and must be an array.");

        var habit = await HabitToolHelpers.FindHabitAsync(habitRepository, habitId, userId, ct);
        if (habit is null)
            return HabitToolHelpers.HabitNotFoundResult(habitId);

        if (hasAppend)
        {
            var text = append.GetString()!;
            var validation = habit.CanAppendChecklistItem(text);
            if (validation.IsFailure)
                return ToolResult.FromFailure(validation);
            var appendCommand = new AppendChecklistItemCommand(userId, habitId, text);
            if (checkOnly)
                return await ChatToolArgumentCheck.CheckCommandAsync(mediator, appendCommand, ct);
            var appended = await mediator.Send(appendCommand, ct);
            return appended.IsFailure ? ToolResult.FromFailure(appended)
                : new ToolResult(true, EntityId: habitId.ToString(), EntityName: habit.Title);
        }

        var items = JsonArgumentParser.ParseChecklistItems(args) ?? new List<ChecklistItem>();
        if (GrowsWithoutStoredItems(habit, items))
            return new ToolResult(false, Error: StoredItemsLost);

        var command = new UpdateChecklistCommand(userId, habitId, items);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);

        if (result.IsFailure)
            return ToolResult.FromFailure(result);

        return new ToolResult(true, EntityId: habitId.ToString(), EntityName: habit.Title);
    }

    private async Task<ToolResult> ExecuteItemsAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var (items, error) = HabitItemsArgument.Read(args, "habit_id", "item_to_add", "checklist_items");
        if (items is null)
            return new ToolResult(false, Error: error);

        var ids = items.Select(item => item.HabitId).ToList();
        var habits = (await habitRepository.FindAsync(habit => habit.UserId == userId && ids.Contains(habit.Id), ct))
            .ToDictionary(habit => habit.Id);
        var targets = new List<BulkChecklistItem>();
        foreach (var group in items.GroupBy(item => item.HabitId))
        {
            var habit = habits.GetValueOrDefault(group.Key);
            var (checklist, itemError) = ReadChecklist([.. group.Select(item => item.Element)], habit);
            if (checklist is null)
                return new ToolResult(false, Error: habit is null ? itemError : $"{habit.Title}: {itemError}");
            targets.Add(new BulkChecklistItem(group.Key, checklist));
        }

        var command = new BulkUpdateChecklistCommand(userId, targets);
        return checkOnly
            ? await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct)
            : await BulkItemsToolResult.ExecuteAsync<BulkUpdateChecklistCommand, BulkUpdateChecklistResult>(
                mediator, command, result => result.Results, "Updated the checklist of", ct);
    }

    /// <summary>
    /// The full list that the items of one habit save. Each <c>item_to_add</c> keeps each stored item and adds one at the end, so a
    /// habit can have many of them. A full list stands alone. A habit that does not exist gets its list as it is. The command then
    /// fails only that habit, and only a list over a limit.
    /// </summary>
    private static (IReadOnlyList<ChecklistItem>? Checklist, string? Error) ReadChecklist(IReadOnlyList<JsonElement> items, Habit? habit)
    {
        var added = new List<ChecklistItem>();
        foreach (var item in items)
        {
            var hasAppend = item.TryGetProperty("item_to_add", out var append) && append.ValueKind != JsonValueKind.Null;
            var hasItems = item.TryGetProperty("checklist_items", out var list) && list.ValueKind != JsonValueKind.Null;
            if (hasAppend == hasItems)
                return (null, "Each item needs item_to_add or a checklist_items array, never both.");
            if (hasItems)
                return items.Count == 1 ? ReadFullList(item, list, habit)
                    : (null, $"A habit with a checklist_items array may appear once in items. {item.GetProperty("habit_id").GetString()} repeats.");
            if (append.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(append.GetString()))
                return (null, "item_to_add must be a text that is not empty.");
            added.Add(new ChecklistItem(append.GetString()!, false));
        }
        return ([.. habit?.ChecklistItems ?? [], .. added], null);
    }

    private static (IReadOnlyList<ChecklistItem>? Checklist, string? Error) ReadFullList(JsonElement item, JsonElement list, Habit? habit)
    {
        if (list.ValueKind != JsonValueKind.Array)
            return (null, "checklist_items must be an array.");
        var items = JsonArgumentParser.ParseChecklistItems(item) ?? [];
        return habit is not null && GrowsWithoutStoredItems(habit, items) ? (null, StoredItemsLost) : (items, null);
    }

    private const string StoredItemsLost = "Adding checklist items must preserve every stored item's text, order and checked state. Send only item_to_add to append one item safely.";

    private static bool GrowsWithoutStoredItems(Habit habit, IReadOnlyList<ChecklistItem> items) =>
        items.Count > habit.ChecklistItems.Count && !items.Take(habit.ChecklistItems.Count).SequenceEqual(habit.ChecklistItems);
}
