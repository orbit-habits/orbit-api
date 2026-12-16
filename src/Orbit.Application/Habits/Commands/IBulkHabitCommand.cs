namespace Orbit.Application.Habits.Commands;

/// <summary>
/// A bulk habit command carrying the owning user and a list of per-habit items.
/// Lets the shared validation base treat bulk log/skip commands uniformly.
/// </summary>
public interface IBulkHabitCommand<out TItem>
    where TItem : IBulkHabitItem
{
    Guid UserId { get; }
    IReadOnlyList<TItem> Items { get; }
}

/// <summary>A single item within a bulk habit command, identified by its habit id.</summary>
public interface IBulkHabitItem
{
    Guid HabitId { get; }
}

/// <summary>One result of a bulk habit command: the habit, its status and, for a failed item, the error and its code.</summary>
public interface IBulkItemResult
{
    BulkItemStatus Status { get; }
    Guid HabitId { get; }
    string? Error { get; }
    string? ErrorCode { get; }
}
