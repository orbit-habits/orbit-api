using MediatR;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;
using System.Text.Json.Serialization;

namespace Orbit.Application.Habits.Queries;

public record HabitChildResponse(
    Guid Id,
    string Title,
    string? Description,
    Domain.Enums.FrequencyUnit? FrequencyUnit,
    int? FrequencyQuantity,
    bool IsBadHabit,
    bool IsCompleted,
    bool IsGeneral,
    bool IsFlexible,
    IReadOnlyList<DayOfWeek> Days,
    DateOnly DueDate,
    TimeOnly? DueTime,
    TimeOnly? DueEndTime,
    DateOnly? EndDate,
    int? Position,
    IReadOnlyList<ChecklistItem> ChecklistItems,
    bool IsOverdue,
    IReadOnlyList<HabitChildResponse> Children,
    string? Emoji = null,
    int? IntervalWeeks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTime? CreatedAtUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Domain.Enums.HabitSchedule? Schedule = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateOnly? StartDate = null,
    IReadOnlyList<HabitTagItem>? Tags = null,
    bool? ReminderEnabled = null,
    IReadOnlyList<int>? ReminderTimes = null,
    IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
    IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
    bool? SlipAlertEnabled = null,
    Guid? ParentHabitId = null,
    string? ParentTitle = null,
    RepeatReminderOptions? RepeatReminder = null,
    DateTime? NextReminderAtUtc = null,
    IReadOnlyList<int>? MonthDays = null);

public record HabitDetailResponse(
    Guid Id,
    string Title,
    string? Description,
    Domain.Enums.FrequencyUnit? FrequencyUnit,
    int? FrequencyQuantity,
    bool IsBadHabit,
    bool IsCompleted,
    bool IsGeneral,
    bool IsFlexible,
    DateOnly DueDate,
    TimeOnly? DueTime,
    TimeOnly? DueEndTime,
    DateOnly? EndDate,
    IReadOnlyList<DayOfWeek> Days,
    int? Position,
    bool ReminderEnabled,
    IReadOnlyList<int> ReminderTimes,
    IReadOnlyList<ScheduledReminderTime> ScheduledReminders,
    IReadOnlyList<ChecklistItem> ChecklistItems,
    DateTime CreatedAtUtc,
    IReadOnlyList<HabitChildResponse> Children,
    string? Emoji = null,
    int? IntervalWeeks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<LinkedGoalDto>? LinkedGoals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? SlipAlertEnabled = null,
    IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Domain.Enums.HabitSchedule? Schedule = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateOnly? StartDate = null,
    IReadOnlyList<HabitTagItem>? Tags = null,
    DateOnly? ScheduledStartDate = null,
    int? OriginalDayOfMonth = null,
    Guid? ParentId = null,
    Guid? ParentHabitId = null,
    string? ParentTitle = null,
    RepeatReminderOptions? RepeatReminder = null,
    DateTime? NextReminderAtUtc = null,
    IReadOnlyList<int>? MonthDays = null,
    DateOnly? MovedOccurrenceDate = null,
    IReadOnlyList<DateOnly>? SetAsideDates = null);

public record GetHabitByIdQuery(Guid UserId, Guid HabitId) : IRequest<Result<HabitDetailResponse>>;

public class GetHabitByIdQueryHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<HabitLog> habitLogRepository,
    IUserDateService userDateService,
    IRepeatReminderReader repeatReminderReader) : IRequestHandler<GetHabitByIdQuery, Result<HabitDetailResponse>>
{
    public async Task<Result<HabitDetailResponse>> Handle(GetHabitByIdQuery request, CancellationToken cancellationToken)
    {
        var habits = await habitRepository.FindAsync(
            h => h.Id == request.HabitId && h.UserId == request.UserId,
            q => q.Include(h => h.Goals).Include(h => h.Tags)
                .Include(h => h.Children).ThenInclude(c => c.Tags)
                .Include(h => h.Children).ThenInclude(c => c.Children).ThenInclude(c => c.Tags)
                .Include(h => h.Children).ThenInclude(c => c.Children).ThenInclude(c => c.Children).ThenInclude(c => c.Tags)
                .Include(h => h.Children).ThenInclude(c => c.Children).ThenInclude(c => c.Children)
                    .ThenInclude(c => c.Children).ThenInclude(c => c.Tags).AsSplitQuery(),
            cancellationToken);

        var habit = habits.Count > 0 ? habits[0] : null;
        if (habit is null)
            return Result.Failure<HabitDetailResponse>(ErrorMessages.HabitNotFound);

        var userToday = await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var weekStartDay = await userDateService.GetUserWeekStartDayAsync(request.UserId, cancellationToken);
        var descendantLogsByHabitId = await HabitDetailDescendantLogLoader.LoadAsync(
            habitLogRepository,
            habit,
            userToday,
            cancellationToken);
        var children = HabitDetailChildMapper.MapChildren(habit, userToday, weekStartDay, descendantLogsByHabitId);
        var movedResolved = HabitScheduleService.OpenFrom(habit) is var open && open != habit.NextDueDate
            && await habitLogRepository.AnyAsync(log => log.HabitId == habit.Id && log.Date == open
                && !log.IsDeleted && log.Value >= 0, cancellationToken);
        var parentTitle = habit.ParentHabitId is { } parentId
            ? (await habitRepository.ProjectAsync(h => h.Id == parentId && h.UserId == request.UserId,
                query => query.Select(h => h.Title), cancellationToken)).FirstOrDefault()
            : null;

        var detail = HabitDetailMapper.Map(
            habit, HabitScheduleService.DisplayDueDate(habit, _ => movedResolved), children, parentTitle) with
        {
            LinkedGoals = habit.Goals.Select(g => new LinkedGoalDto(g.Id, g.Title)).ToList(),
            SlipAlertEnabled = habit.SlipAlertEnabled,
            Tags = habit.Tags.Select(t => new HabitTagItem(t.Id, t.Name, t.Color)).ToList()
        };
        return Result.Success(await RepeatReminderResponseEnricher.EnrichAsync(
            detail, request.UserId, repeatReminderReader, cancellationToken));
    }
}

internal static class HabitDetailDescendantLogLoader
{
    private const int DescendantLogLookbackDays = AppConstants.MaxReadRangeDays;

    public static async Task<IReadOnlyDictionary<Guid, IReadOnlyCollection<HabitLog>>> LoadAsync(
        IGenericRepository<HabitLog> habitLogRepository,
        Habit root,
        DateOnly userToday,
        CancellationToken cancellationToken)
    {
        var descendantIds = new HashSet<Guid>();
        CollectDescendantIds(root, descendantIds);
        if (descendantIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyCollection<HabitLog>>();

        var descendantLogCutoff = userToday.AddDays(-DescendantLogLookbackDays);
        var descendantLogs = await habitLogRepository.ProjectAsync(
            l => descendantIds.Contains(l.HabitId)
                && l.Date >= descendantLogCutoff
                && l.Date <= userToday,
            query => query.Select(l => new HabitMetricLog(l.HabitId, l.Date, l.Value, l.IsDeleted)),
            cancellationToken);

        return descendantLogs
            .Where(log => !log.IsDeleted)
            .GroupBy(log => log.HabitId, log => HabitLog.FromSummaryRead(log.HabitId, log.Date, log.Value))
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyCollection<HabitLog>)group.ToList());
    }

    private static void CollectDescendantIds(Habit parent, ISet<Guid> descendantIds)
    {
        foreach (var child in parent.Children.Where(child => descendantIds.Add(child.Id)))
            CollectDescendantIds(child, descendantIds);
    }
}

internal static class HabitDetailMapper
{
    /// <summary>
    /// Maps the fields that both detail reads fill in the same way. The reader sets the linked goals, the slip alert and
    /// the tags that it loaded: a client reads null as not loaded.
    /// </summary>
    public static HabitDetailResponse Map(
        Habit habit, DateOnly dueDate, IReadOnlyList<HabitChildResponse> children, string? parentTitle) => new(
        habit.Id,
        habit.Title,
        habit.Description,
        habit.FrequencyUnit,
        habit.FrequencyQuantity,
        habit.IsBadHabit,
        habit.IsCompleted,
        habit.Schedule == HabitSchedule.General,
        habit.Schedule == HabitSchedule.Flexible,
        dueDate,
        habit.DueTime,
        habit.DueEndTime,
        habit.EndDate,
        habit.Days.ToList(),
        habit.Position,
        habit.ReminderEnabled,
        habit.ReminderTimes,
        habit.GetScheduledRemindersForLegacyClients(),
        habit.ChecklistItems,
        habit.CreatedAtUtc,
        children,
        Emoji: habit.Emoji,
        IntervalWeeks: habit.IntervalWeeks,
        MonthDays: habit.MonthDays,
        RelativeReminders: habit.RelativeReminders,
        RepeatReminder: habit.RepeatReminder,
        Schedule: habit.Schedule,
        StartDate: habit.StartDate,
        ScheduledStartDate: habit.ScheduledStartDate,
        MovedOccurrenceDate: habit.MovedOccurrenceDate,
        SetAsideDates: habit.SetAsideDates,
        OriginalDayOfMonth: habit.OriginalDayOfMonth,
        ParentId: habit.ParentHabitId,
        ParentHabitId: habit.ParentHabitId,
        ParentTitle: parentTitle);
}

internal static class HabitDetailChildMapper
{
    /// <param name="tagsLoaded">
    /// False when the read did not load the tags. Each child then sends null, which a client reads as not loaded.
    /// </param>
    public static List<HabitChildResponse> MapChildren(
        Habit parent,
        DateOnly userToday,
        int weekStartDay,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<HabitLog>>? descendantLogsByHabitId = null,
        bool tagsLoaded = true) =>
        parent.Children
            .OrderBy(c => c.Position ?? int.MaxValue)
            .ThenBy(c => c.CreatedAtUtc)
            .Select(c => MapChild(c, parent.Title, userToday, weekStartDay, descendantLogsByHabitId, tagsLoaded))
            .ToList();

    private static HabitChildResponse MapChild(
        Habit child,
        string parentTitle,
        DateOnly userToday,
        int weekStartDay,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<HabitLog>>? descendantLogsByHabitId,
        bool tagsLoaded) => new(
        child.Id,
        child.Title,
        child.Description,
        child.FrequencyUnit,
        child.FrequencyQuantity,
        child.IsBadHabit,
        child.IsCompleted,
        child.Schedule == HabitSchedule.General,
        child.Schedule == HabitSchedule.Flexible,
        child.Days.ToList(),
        HabitScheduleService.DisplayDueDate(child, date => GetLogs(child, descendantLogsByHabitId)
            .Any(log => !log.IsDeleted && log.Date == date && log.Value >= 0)),
        child.DueTime,
        child.DueEndTime,
        child.EndDate,
        child.Position,
        child.ChecklistItems,
        DetermineOverdueStatus(child, userToday, weekStartDay, descendantLogsByHabitId),
        MapChildren(child, userToday, weekStartDay, descendantLogsByHabitId, tagsLoaded),
        Emoji: child.Emoji,
        IntervalWeeks: child.IntervalWeeks,
        MonthDays: child.MonthDays,
        CreatedAtUtc: child.CreatedAtUtc,
        Schedule: child.Schedule,
        StartDate: child.StartDate,
        Tags: tagsLoaded ? child.Tags.Select(t => new HabitTagItem(t.Id, t.Name, t.Color)).ToList() : null,
        ReminderEnabled: child.ReminderEnabled,
        ReminderTimes: child.ReminderTimes,
        ScheduledReminders: child.GetScheduledRemindersForLegacyClients(),
        RelativeReminders: child.RelativeReminders,
            RepeatReminder: child.RepeatReminder,
        SlipAlertEnabled: child.SlipAlertEnabled,
        ParentHabitId: child.ParentHabitId,
        ParentTitle: parentTitle);

    private static bool DetermineOverdueStatus(
        Habit habit,
        DateOnly userToday,
        int weekStartDay,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<HabitLog>>? descendantLogsByHabitId)
    {
        if (habit.IsCompleted || habit.Schedule == HabitSchedule.Flexible || habit.IsBadHabit)
            return false;

        if (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General)
        {
            return habit.NextDueDate < userToday
                && (!habit.EndDate.HasValue || habit.EndDate.Value >= userToday);
        }

        if (HabitScheduleService.GetScheduledDates(habit, userToday, userToday, weekStartDay).Contains(userToday))
            return false;

        return HasMissedRecentOccurrence(habit, userToday, weekStartDay, descendantLogsByHabitId);
    }

    private static bool HasMissedRecentOccurrence(
        Habit habit,
        DateOnly userToday,
        int weekStartDay,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<HabitLog>>? descendantLogsByHabitId)
    {
        var qty = habit.FrequencyQuantity ?? 1;
        var lookbackDays = HabitScheduleService.GetLookbackDays(habit.FrequencyUnit, qty);
        var lookbackStart = userToday.AddDays(-lookbackDays);

        if (HabitScheduleService.OpenFrom(habit) > lookbackStart)
            lookbackStart = HabitScheduleService.OpenFrom(habit);

        var pastDates = HabitScheduleService.GetScheduledDates(
            habit,
            lookbackStart,
            userToday.AddDays(-1),
            weekStartDay);
        var logDates = GetLogs(habit, descendantLogsByHabitId).Select(l => l.Date).ToHashSet();

        return pastDates.Any(d => !logDates.Contains(d));
    }

    private static IReadOnlyCollection<HabitLog> GetLogs(
        Habit habit,
        IReadOnlyDictionary<Guid, IReadOnlyCollection<HabitLog>>? descendantLogsByHabitId)
    {
        if (descendantLogsByHabitId is null)
            return habit.Logs;

        return descendantLogsByHabitId.TryGetValue(habit.Id, out var logs)
            ? logs
            : Array.Empty<HabitLog>();
    }
}
