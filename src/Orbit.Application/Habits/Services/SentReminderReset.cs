using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Habits.Services;

/// <summary>
/// What decides whether a habit fires its reminders again today: the due time, the reminder switch and the reminder times.
/// Take it before an update and ask <see cref="ChangedBy"/> after it.
/// </summary>
internal sealed class ReminderSetup
{
    private readonly TimeOnly? _dueTime;
    private readonly bool _enabled;
    private readonly HashSet<RelativeReminderTime> _times;

    private ReminderSetup(Habit habit)
    {
        _dueTime = habit.DueTime;
        _enabled = habit.ReminderEnabled;
        _times = Times(habit).ToHashSet();
    }

    public static ReminderSetup Of(Habit habit) => new(habit);

    public bool ChangedBy(Habit habit) =>
        _dueTime != habit.DueTime || _enabled != habit.ReminderEnabled || !_times.SetEquals(Times(habit));

    private static IEnumerable<RelativeReminderTime> Times(Habit habit) =>
        habit.ScheduledReminders.Select(RelativeReminderTime.FromScheduled)
            .Concat(habit.DueTime.HasValue
                ? habit.RelativeReminders.Concat(habit.ReminderTimes.Select(minutes => new RelativeReminderTime(minutes)))
                : []);
}

internal static class SentReminderReset
{
    /// <summary>
    /// Removes the reminders already sent today for the habits, so a reminder moved to later today fires again.
    /// One read covers every habit, and the removal rides on the caller's save.
    /// </summary>
    public static async Task ClearTodayAsync(IGenericRepository<SentReminder> repository,
        IReadOnlyCollection<Guid> habitIds, DateOnly today, CancellationToken cancellationToken)
    {
        if (habitIds.Count == 0)
            return;

        var sent = await repository.FindAsync(
            reminder => habitIds.Contains(reminder.HabitId) && reminder.Date == today, cancellationToken);
        if (sent.Count > 0)
            repository.RemoveRange(sent);
    }
}
