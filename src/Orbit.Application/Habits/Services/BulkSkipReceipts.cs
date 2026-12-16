using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Services;

/// <summary>
/// The undo receipts of one bulk skip. An item that sends its own skip id can be undone later with that id, like a single skip.
/// The receipts take one read of the known ids, one read of the log states and one save for the whole call.
/// </summary>
internal sealed class BulkSkipReceipts(
    IGenericRepository<HabitSkipUndo> skipUndos, IGenericRepository<HabitLog> habitLogs, Guid userId)
{
    private const string SupersededState = "superseded";

    private readonly Dictionary<Guid, HabitSkipUndo> _known = [];
    private readonly List<(HabitSkipUndo Receipt, Habit Habit, Guid? SkipLogId)> _taken = [];

    public async Task LoadAsync(IReadOnlyList<BulkSkipItem> items, CancellationToken cancellationToken)
    {
        var ids = items.Where(item => item.SkipId.HasValue).Select(item => item.SkipId!.Value).ToHashSet();
        if (ids.Count == 0)
            return;
        foreach (var receipt in await skipUndos.FindAsync(skip => ids.Contains(skip.Id), cancellationToken))
            _known[receipt.Id] = receipt;
    }

    /// <summary>The answer for a skip id that already has a receipt: the same skip again succeeds, and any other use conflicts.</summary>
    public Result? Repeat(BulkSkipItem item)
    {
        if (item.SkipId is not { } skipId || !_known.TryGetValue(skipId, out var receipt))
            return null;
        return receipt.UserId == userId && receipt.HabitId == item.HabitId && !receipt.IsUndone
            ? Result.Success()
            : Result.Failure(DomainErrors.SkipUndoConflict);
    }

    /// <summary>Records the habit before its skip. Call <see cref="Keep"/> after the skip succeeds.</summary>
    public static Pending? Before(BulkSkipItem item, Habit? habit) =>
        item.SkipId is { } skipId && habit is not null && HabitSkipUndo.Create(skipId, habit) is { IsSuccess: true } receipt
            ? new Pending(receipt.Value, habit, habit.Logs.Select(log => log.Id).ToHashSet())
            : null;

    public void Keep(Pending? pending)
    {
        if (pending is null)
            return;
        var skipLogId = pending.Habit.Logs.Where(log => !pending.PreviousLogIds.Contains(log.Id))
            .Select(log => (Guid?)log.Id).SingleOrDefault();
        _known[pending.Receipt.Id] = pending.Receipt;
        _taken.Add((pending.Receipt, pending.Habit, skipLogId));
    }

    /// <summary>
    /// Seals each receipt with the saved state of its habit, so call it after the skips are saved. When one call skips a habit
    /// more than once, only the last skip can be undone, because a later skip always closes the undo of an earlier one.
    /// </summary>
    public async Task SaveAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        if (_taken.Count == 0)
            return;
        var habits = _taken.Select(taken => taken.Habit).DistinctBy(habit => habit.Id).ToList();
        var states = await SkipUndoLogState.ReadManyAsync(habitLogs, habits, cancellationToken);
        var last = _taken.GroupBy(taken => taken.Habit.Id).ToDictionary(group => group.Key, group => group.Last().Receipt.Id);
        foreach (var (receipt, habit, skipLogId) in _taken)
        {
            receipt.Seal(habit, skipLogId, last[habit.Id] == receipt.Id ? states[habit.Id] : SupersededState);
            await skipUndos.AddAsync(receipt, cancellationToken);
        }
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }

    internal sealed record Pending(HabitSkipUndo Receipt, Habit Habit, HashSet<Guid> PreviousLogIds);
}
