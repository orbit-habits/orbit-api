using Orbit.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public sealed record ChatHabitCandidate(
    HabitScheduleSnapshot Schedule,
    string Title,
    int? Position,
    DateTime UpdatedAtUtc,
    bool CompletedToday,
    string? Emoji,
    bool MovedOccurrenceResolved = false)
{
    public const string QueryTag = "ai-habit-candidates";

    public static IQueryable<ChatHabitCandidate> Select(IQueryable<Habit> query, DateOnly today) =>
        query.TagWith(QueryTag).Select(habit => new ChatHabitCandidate(
            new HabitScheduleSnapshot(habit.Id, habit.ParentHabitId, habit.FrequencyUnit, habit.FrequencyQuantity,
                habit.IntervalWeeks, habit.NextDueDate, habit.ScheduledStartDate, habit.OriginalDayOfMonth,
                habit.EndDate, habit.CreatedAtUtc, habit.DeletedAtUtc, habit.IsDeleted, habit.IsBadHabit,
                habit.IsCompleted, habit.Days.ToList(), habit.Schedule, habit.StartDate, habit.MonthDays, habit.MovedOccurrenceDate)
            { SetAsideDates = habit.SetAsideDates },
            habit.Title, habit.Position, habit.UpdatedAtUtc,
            habit.Logs.Any(log => !log.IsDeleted && log.Date == today && log.Value > 0 && !log.IsSlip), habit.Emoji,
            habit.MovedOccurrenceDate != null
                && habit.Logs.Any(log => !log.IsDeleted && log.Date == habit.MovedOccurrenceDate && log.Value >= 0)));

    internal Habit ToHabit(Guid userId)
    {
        var habit = Habit.FromScheduleSnapshot(Schedule, userId);
        habit.LoadScheduleCandidateFieldsForRead(Title, null, Position, [], Emoji);
        if (MovedOccurrenceResolved && Schedule.MovedOccurrenceDate is { } moved)
            habit.LoadScheduleLogsForRead([HabitLog.FromSummaryRead(habit.Id, moved, 1)]);
        habit.UpdatedAtUtc = UpdatedAtUtc;
        return habit;
    }
}
