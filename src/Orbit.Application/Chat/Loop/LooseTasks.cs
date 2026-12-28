using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Loop;

/// <summary>
/// What a waiting group leaves out. A model that joins many tasks forgets some of them, and it cannot see that in its own
/// call. So the result of the call names them, and the card shows the ones that the model leaves alone.
/// </summary>
internal static class LooseTasks
{
    private const int Most = 60;

    /// <summary>The open one-time tasks of today and before that stand alone and that no waiting change touches. It is null when no waiting change puts an item that exists into a group.</summary>
    public static IReadOnlyList<string>? Outside(AccountRecords account, IReadOnlyList<WaitingChange> waiting, ShortIds ids) => Lines(Alone(account, waiting)
        .Select(habit => $"[{ids.Of(habit.Id)}] {AccountPicture.Line(habit.Title, 120)} | {AccountPicture.Date(habit.NextDueDate)}"));

    /// <summary>The same tasks for the card, so that the person sees that no task was forgotten.</summary>
    public static IReadOnlyList<PendingOperationSubItem>? OnCard(AccountRecords account, IReadOnlyList<WaitingChange> waiting) =>
        Alone(account, waiting).Take(Most).Select(habit => new PendingOperationSubItem(habit.Id, habit.Title, PendingOperationSubItemStates.Stays, habit.Emoji)).ToArray()
            is { Length: > 0 } found ? found : null;

    private static IEnumerable<Habit> Alone(AccountRecords account, IReadOnlyList<WaitingChange> waiting)
    {
        if (!waiting.Any(JoinsItems)) return [];
        var touched = waiting.SelectMany(change => change.Preview.Items ?? []).SelectMany(item => Inside(item.SubItems)
            .Select(inside => inside.EntityId).Prepend(item.EntityId)).OfType<Guid>().ToHashSet();
        var groups = account.Habits.Where(habit => habit.ParentHabitId is not null && !habit.IsCompleted).Select(habit => habit.ParentHabitId!.Value).ToHashSet();
        return account.Habits.Where(habit => habit is { ParentHabitId: null, IsCompleted: false, IsBadHabit: false, Schedule: HabitSchedule.OneTime }
                && habit.NextDueDate <= account.Today && !groups.Contains(habit.Id) && !touched.Contains(habit.Id)).OrderBy(habit => habit.NextDueDate);
    }

    /// <summary>The items of the waiting groups that have no icon, in the account and in the call. The items that stay count only when the waiting changes give icons, so a request to fill one group changes nothing else.</summary>
    public static IReadOnlyList<string>? WithNoIcon(IReadOnlyList<WaitingChange> waiting, ShortIds ids)
    {
        if (!waiting.Any(JoinsItems)) return null;
        var given = waiting.SelectMany(change => change.Preview.Items ?? []).Where(item => item.SubItems is null && item.Fields.Any(field => field is { Field: "emoji", NewValue.Length: > 0 }))
            .Select(item => item.EntityId).OfType<Guid>().ToHashSet();
        return Lines(waiting.SelectMany(change => change.Preview.Items ?? []).SelectMany(item => Inside(item.SubItems))
            .Where(item => (given.Count > 0 || item.State != PendingOperationSubItemStates.Stays) && string.IsNullOrWhiteSpace(item.Emoji) && !(item.EntityId is { } id && given.Contains(id)))
            .Select(item => (item.EntityId is { } id ? $"[{ids.Of(id)}] " : string.Empty) + AccountPicture.Line(item.Name, 120)));
    }

    private static bool JoinsItems(WaitingChange change) =>
        (change.Preview.Items ?? []).Any(item => Inside(item.SubItems).Any(inside => inside.State == PendingOperationSubItemStates.Moves));

    private static IEnumerable<PendingOperationSubItem> Inside(IReadOnlyList<PendingOperationSubItem>? items) =>
        (items ?? []).SelectMany(item => Inside(item.SubItems).Prepend(item));

    private static IReadOnlyList<string>? Lines(IEnumerable<string> lines) => lines.Take(Most).ToArray() is { Length: > 0 } found ? found : null;
}
