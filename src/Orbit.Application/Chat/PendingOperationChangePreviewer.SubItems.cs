using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using static Orbit.Application.Chat.Tools.ToolArgumentNames;

namespace Orbit.Application.Chat;

public sealed partial class PendingOperationChangePreviewer
{
    /// <summary>What the preview of a new or a filled group reads to show every level that the group will have.</summary>
    private sealed record GroupContents(IReadOnlyList<Habit> Known, ILookup<Guid, Habit> Open);

    /// <summary>
    /// Reads the open sub-habits of the account when the call names an item that exists. An item that the call puts into a group is in the tree
    /// at its new place only. A group that the call only fills keeps its place inside its own group.
    /// </summary>
    private async Task<GroupContents> LoadGroupContentsAsync(Guid userId, JsonElement habits, IReadOnlyList<Habit> known, CancellationToken ct)
    {
        var filled = habits.ValueKind == JsonValueKind.Array
            ? habits.EnumerateArray().Where(root => root.ValueKind == JsonValueKind.Object && !root.TryGetProperty(ParentHabitId, out _))
                .SelectMany(root => DependencyIds(root, HabitId)).ToHashSet() : [];
        var named = CreationNodes(habits).SelectMany(node => DependencyIds(node, HabitId)).ToHashSet();
        IReadOnlyList<Habit> open = named.Count == 0 ? [] : await habitRepository.FindAsync(habit => habit.UserId == userId && !habit.IsDeleted
            && !habit.IsCompleted && habit.ParentHabitId != null, query => query.AsNoTracking(), ct);
        return new(known, open.Where(habit => habit.ParentHabitId is not null && (!named.Contains(habit.Id) || filled.Contains(habit.Id)))
            .ToLookup(habit => habit.ParentHabitId!.Value));
    }

    private static IReadOnlyList<PendingOperationSubItem>? SubItems(JsonElement source, Habit? existing, GroupContents contents)
    {
        var items = new List<PendingOperationSubItem>();
        if (source.ValueKind == JsonValueKind.Object && source.TryGetProperty(SubHabits, out var children) && children.ValueKind == JsonValueKind.Array)
            items.AddRange(children.EnumerateArray().Where(child => child.ValueKind == JsonValueKind.Object).Select(child => NamedSubItem(child, existing, contents)));
        if (existing is not null) items.AddRange(StoredSubItems(existing.Id, contents));
        return items.Count == 0 ? null : items;
    }

    private static PendingOperationSubItem NamedSubItem(JsonElement source, Habit? parent, GroupContents contents)
    {
        var existing = TryReadId(source, HabitId, out var id) ? contents.Known.FirstOrDefault(habit => habit.Id == id) : null;
        var name = source.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null;
        var state = existing is null ? PendingOperationSubItemStates.New
            : parent is not null && existing.ParentHabitId == parent.Id ? PendingOperationSubItemStates.Stays : PendingOperationSubItemStates.Moves;
        return new(existing?.Id, string.IsNullOrWhiteSpace(name) ? existing?.Title ?? string.Empty : name, state,
            AgentArgumentPreview.DraftEmoji(source) ?? existing?.Emoji, SubItems(source, existing, contents));
    }

    private static IEnumerable<PendingOperationSubItem> StoredSubItems(Guid parentId, GroupContents contents) =>
        HabitAppListOrder.Level(contents.Open[parentId]).Select(habit => new PendingOperationSubItem(habit.Id, habit.Title,
            PendingOperationSubItemStates.Stays, habit.Emoji, StoredSubItems(habit.Id, contents).ToArray() is { Length: > 0 } inside ? inside : null));

    /// <summary>One card joins changes that were made apart. An item that another change of the card deletes or moves does not stay in its old group.</summary>
    private static IReadOnlyList<PendingOperationItem> WithoutLeavers(IReadOnlyList<PendingOperationItem> items)
    {
        if (items.All(item => item.SubItems is null)) return items;
        var leaves = items.Where(item => item.EntityId is not null && (item.RemovesData == true
                || item.SubItems is null && item.Fields.Any(field => field.Field == ParentHabitId && field.OldValue != field.NewValue)))
            .Select(item => item.EntityId!.Value).Concat(items.SelectMany(item => Placed(item.SubItems))).ToHashSet();
        return [.. items.Select(item => item with { SubItems = Stay(item.SubItems) })];

        IReadOnlyList<PendingOperationSubItem>? Stay(IReadOnlyList<PendingOperationSubItem>? inside)
        {
            var kept = inside?.Where(item => item.State != PendingOperationSubItemStates.Stays || item.EntityId is not { } id || !leaves.Contains(id))
                .Select(item => item with { SubItems = Stay(item.SubItems) }).ToArray();
            return kept is { Length: > 0 } ? kept : null;
        }
    }

    private static IEnumerable<Guid> Placed(IReadOnlyList<PendingOperationSubItem>? inside) => (inside ?? []).SelectMany(item =>
        Placed(item.SubItems).Concat(item is { State: PendingOperationSubItemStates.Moves, EntityId: { } id } ? [id] : []));
}
