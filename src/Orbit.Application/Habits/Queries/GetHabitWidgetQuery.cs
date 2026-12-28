using MediatR;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Queries;

public record HabitWidgetItem(
    Guid Id,
    string Title,
    bool IsCompleted,
    bool IsOverdue,
    TimeOnly? DueTime,
    int ChecklistChecked,
    int ChecklistTotal,
    bool IsBadHabit,
    IReadOnlyList<HabitWidgetItem> Children,
    bool HasSubHabits);

public record HabitWidgetResponse(
    int DayOffset,
    string Language,
    int CurrentStreak,
    IReadOnlyList<HabitWidgetItem> Items,
    string? EmptyReason = null,
    bool Uses24HourClock = true);

public record GetHabitWidgetQuery(Guid UserId) : IRequest<Result<HabitWidgetResponse>>;

public class GetHabitWidgetQueryHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IGenericRepository<User> userRepository,
    IUserDateService userDateService,
    IUnitOfWork unitOfWork) : IRequestHandler<GetHabitWidgetQuery, Result<HabitWidgetResponse>>
{
    public async Task<Result<HabitWidgetResponse>> Handle(GetHabitWidgetQuery request, CancellationToken cancellationToken)
    {
        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null)
            return Result.Failure<HabitWidgetResponse>(ErrorMessages.UserNotFound);

        var today = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        await HabitScheduleService.AdvanceStaleBadHabitDueDates(
            habitRepository,
            unitOfWork,
            request.UserId,
            today,
            cancellationToken,
            user.WeekStartDay);

        var habits = await LoadWidgetHabits(request.UserId, today, user.WeekStartDay, cancellationToken);
        var dueDateResolution = await HabitDueDateResolutionLoader.LoadAsync(
            request.UserId,
            habitLogRepository,
            habits,
            today.AddDays(-AppConstants.MaxReadRangeDays),
            cancellationToken);
        var lookup = habits.ToLookup(h => h.ParentHabitId);
        var todayItems = BuildItems(lookup, today, user.WeekStartDay, dueDateResolution);

        var selectedOffset = 0;
        var selectedItems = todayItems;
        string? emptyReason = null;
        if (ShouldShowTomorrow(todayItems))
        {
            var tomorrow = today.AddDays(1);
            var tomorrowItems = BuildItems(lookup, tomorrow, user.WeekStartDay, dueDateResolution);
            if (tomorrowItems.Count > 0)
            {
                selectedOffset = 1;
                selectedItems = tomorrowItems;
            }
            else
            {
                selectedItems = [];
                emptyReason = todayItems.Count == 0 ? "nothing-scheduled" : "all-done";
            }
        }

        return Result.Success(new HabitWidgetResponse(
            selectedOffset,
            user.Language ?? "en",
            user.CurrentStreak,
            selectedItems,
            emptyReason,
            TimeFormatResolver.Uses24HourClock(user.Uses24HourClockPreference, user.TimeZone)));
    }

    private async Task<IReadOnlyList<Habit>> LoadWidgetHabits(
        Guid userId,
        DateOnly today,
        int weekStartDay,
        CancellationToken cancellationToken)
    {
        var rows = await habitRepository.ProjectAsync(
            h => h.UserId == userId && h.Schedule != HabitSchedule.General,
            query => query.Select(h => new WidgetHabitRow(
                new HabitScheduleSnapshot(h.Id, h.ParentHabitId, h.FrequencyUnit, h.FrequencyQuantity,
                    h.IntervalWeeks, h.NextDueDate, h.ScheduledStartDate, h.OriginalDayOfMonth,
                    h.EndDate, h.CreatedAtUtc, h.DeletedAtUtc, h.IsDeleted, h.IsBadHabit,
                    h.IsCompleted, h.Days.ToList(), h.Schedule, h.StartDate, h.MonthDays, h.MovedOccurrenceDate)
                { SetAsideDates = h.SetAsideDates },
                h.Title, h.Position, h.DueTime, h.ChecklistItems)),
            cancellationToken);
        var habits = rows.Select(row =>
        {
            var habit = Habit.FromScheduleSnapshot(row.Schedule, userId);
            habit.LoadWidgetFieldsForRead(row.Title, row.Position, row.DueTime, row.ChecklistItems);
            return habit;
        }).ToList();
        if (habits.Count == 0)
            return habits;

        var logs = await LoadWidgetLogs(habits, today, weekStartDay, cancellationToken);
        foreach (var habit in habits)
            habit.LoadScheduleLogsForRead(logs[habit.Id]
                .Select(log => HabitLog.FromSummaryRead(log.HabitId, log.Date, log.Value)));
        return habits;
    }

    /// <summary>
    /// Reads the logs of the two days that the widget can show. A recurring habit with an open day before today
    /// also needs older logs, because a log on a missed day means that the habit is not overdue. One bound serves
    /// all these habits: the oldest open day of them. A flexible habit needs the logs of its current period, because
    /// they tell if its goal is met.
    /// </summary>
    private async Task<ILookup<Guid, WidgetLogRow>> LoadWidgetLogs(
        List<Habit> habits,
        DateOnly today,
        int weekStartDay,
        CancellationToken cancellationToken)
    {
        var tomorrow = today.AddDays(1);
        var habitIds = habits.Select(habit => habit.Id).ToList();
        var missable = habits.Where(habit => habit.Schedule == HabitSchedule.Recurring
            && !habit.IsBadHabit && HabitScheduleService.OpenFrom(habit) < today).ToList();
        var missableIds = missable.Select(habit => habit.Id).ToList();
        var openFrom = missable.Select(HabitScheduleService.OpenFrom)
            .Append(today).Min();
        var readFrom = today.AddDays(-AppConstants.MaxReadRangeDays);
        if (openFrom < readFrom)
            openFrom = readFrom;
        var flexible = habits.Where(habit => habit.Schedule == HabitSchedule.Flexible).ToList();
        var flexibleIds = flexible.Select(habit => habit.Id).ToList();
        var periodFrom = flexible.Select(habit => HabitScheduleService.GetWindowStart(habit, today, weekStartDay))
            .Append(today).Min();

        var logs = await habitLogRepository.ProjectAsync(
            log => log.Date <= tomorrow
                && ((habitIds.Contains(log.HabitId) && log.Date >= today)
                    || (missableIds.Contains(log.HabitId) && log.Date >= openFrom)
                    || (flexibleIds.Contains(log.HabitId) && log.Date >= periodFrom)),
            query => query.Select(log => new WidgetLogRow(log.HabitId, log.Date, log.Value)),
            cancellationToken);
        return logs.ToLookup(log => log.HabitId);
    }

    public sealed record WidgetLogRow(Guid HabitId, DateOnly Date, decimal Value);
    public sealed record WidgetHabitRow(HabitScheduleSnapshot Schedule, string Title, int? Position, TimeOnly? DueTime,
        IReadOnlyList<ChecklistItem> ChecklistItems);

    private static bool ShouldShowTomorrow(List<HabitWidgetItem> todayItems)
    {
        return todayItems.Count == 0 || todayItems.All(item => item.IsCompleted);
    }

    private static List<HabitWidgetItem> BuildItems(
        ILookup<Guid?, Habit> lookup,
        DateOnly date,
        int weekStartDay,
        IReadOnlySet<Guid> dueDateResolution)
    {
        return lookup[null]
            .OrderBy(h => h.Position ?? int.MaxValue)
            .ThenBy(h => h.CreatedAtUtc)
            .Where(h => IsVisibleOnWidget(h, lookup, date, weekStartDay, dueDateResolution))
            .Select(h => MapItem(h, lookup, date, weekStartDay, dueDateResolution))
            .ToList();
    }

    private static bool IsVisibleOnWidget(
        Habit habit,
        ILookup<Guid?, Habit> lookup,
        DateOnly date,
        int weekStartDay,
        IReadOnlySet<Guid> dueDateResolution)
    {
        var scheduledDates = HabitScheduleService.GetScheduledDates(habit, date, date, weekStartDay);
        var isDue = scheduledDates.Count > 0
            && (habit.Schedule != HabitSchedule.Flexible
                || HabitScheduleService.IsFlexibleHabitDueOnDate(habit, date, habit.Logs, weekStartDay));
        return isDue
            || (!habit.IsCompleted && HabitScheduleService.IsOverdueOnDate(
                habit,
                date,
                weekStartDay,
                dueDateResolution.Contains(habit.Id)))
            || IsLoggedOnDate(habit, date)
            || HasVisibleDescendant(habit.Id, lookup, date, weekStartDay, dueDateResolution);
    }

    private static bool HasVisibleDescendant(
        Guid parentId,
        ILookup<Guid?, Habit> lookup,
        DateOnly date,
        int weekStartDay,
        IReadOnlySet<Guid> dueDateResolution)
    {
        return lookup[parentId].Any(child =>
            IsVisibleOnWidget(child, lookup, date, weekStartDay, dueDateResolution));
    }

    private static HabitWidgetItem MapItem(
        Habit habit,
        ILookup<Guid?, Habit> lookup,
        DateOnly date,
        int weekStartDay,
        IReadOnlySet<Guid> dueDateResolution)
    {
        var children = lookup[habit.Id]
            .OrderBy(h => h.Position ?? int.MaxValue)
            .ThenBy(h => h.CreatedAtUtc)
            .Where(h => IsVisibleOnWidget(h, lookup, date, weekStartDay, dueDateResolution))
            .Select(h => MapItem(h, lookup, date, weekStartDay, dueDateResolution))
            .ToList();
        var isCompleted = habit.IsCompleted || IsLoggedOnDate(habit, date) || (children.Count > 0 && children.All(c => c.IsCompleted));

        return new HabitWidgetItem(
            habit.Id,
            habit.Title,
            isCompleted,
            !isCompleted && HabitScheduleService.IsOverdueOnDate(
                habit,
                date,
                weekStartDay,
                dueDateResolution.Contains(habit.Id)),
            habit.DueTime,
            habit.ChecklistItems.Count(item => item.IsChecked),
            habit.ChecklistItems.Count,
            habit.IsBadHabit,
            children,
            lookup[habit.Id].Any());
    }

    private static bool IsLoggedOnDate(Habit habit, DateOnly date)
    {
        return habit.Logs.Any(log => log.Date == date && log.Value > 0);
    }
}
