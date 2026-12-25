using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Commands;

internal static class HabitUpdateValidation
{
    public static UpdateHabitCommand ToCommand(Guid userId, Guid habitId, HabitUpdateParams update) =>
        new(userId, habitId, update.Title, update.Description,
            update.FrequencyUnit, update.FrequencyQuantity, update.IsBadHabit, update.DueDate,
            IsGeneral: update.Schedule == HabitSchedule.General, ClearEndDate: update.ClearEndDate, Emoji: update.Emoji,
            IntervalWeeks: update.IntervalWeeks, StartDate: update.StartDate, MonthDays: update.MonthDays,
            Options: new UpdateHabitCommandOptions(update.Days, update.DueTime, update.DueEndTime,
                update.ReminderEnabled, update.ReminderTimes, update.SlipAlertEnabled, update.ChecklistItems,
                update.ScheduledReminders, update.EndDate, update.Schedule == HabitSchedule.Flexible, update.RelativeReminders, update.RepeatReminder, update.ClearRepeatReminder));

    public static async Task<Result> ValidateAsync(Guid userId, Habit habit, HabitUpdateParams update,
        IGenericRepository<Habit> repository, CancellationToken ct, IReadOnlyList<Habit>? related = null)
    {
        var fields = await ValidateFieldsAsync(userId, habit, update, repository, ct);
        if (fields.IsFailure)
            return fields;
        return update.Schedule != habit.Schedule || update.ResetCompletion
            ? ValidateGeneral(habit, update.Schedule == HabitSchedule.General, related ?? await LoadRelatedAsync([habit], userId, repository, ct))
            : Result.Success();
    }

    /// <summary>The rules of the fields alone. The caller checks the habit against its parent and its sub-habits.</summary>
    public static async Task<Result> ValidateFieldsAsync(Guid userId, Habit habit, HabitUpdateParams update,
        IGenericRepository<Habit> repository, CancellationToken ct)
    {
        var validation = await new UpdateHabitCommandValidator(repository).ValidateAsync(ToCommand(userId, habit.Id, update), ct);
        return validation.IsValid ? Result.Success() : Result.Failure(validation.ToString());
    }

    public static Task<IReadOnlyList<Habit>> LoadRelatedAsync(IReadOnlyList<Habit> habits, Guid userId,
        IGenericRepository<Habit> repository, CancellationToken ct)
    {
        var ids = habits.Select(h => h.Id).ToArray();
        var parentIds = habits.Where(h => h.ParentHabitId.HasValue).Select(h => h.ParentHabitId!.Value).ToArray();
        return repository.FindAsync(h => h.UserId == userId
            && ((h.ParentHabitId.HasValue && ids.Contains(h.ParentHabitId.Value)) || parentIds.Contains(h.Id)), ct);
    }

    public static Result ValidateGeneral(Habit habit, bool isGeneral, IReadOnlyList<Habit> related) =>
        ValidateGeneral(habit, isGeneral, related, habit.ParentHabitId);

    public static Result ValidateGeneral(Habit habit, bool isGeneral, IReadOnlyList<Habit> related, Guid? finalParentId)
    {
        if (finalParentId is not null)
        {
            var parent = related.FirstOrDefault(h => h.Id == finalParentId);
            if (parent is not null && (parent.Schedule == HabitSchedule.General) != isGeneral)
                return Result.Failure(ErrorMessages.GeneralMismatchWithParent);
        }
        return related.Any(c => c.ParentHabitId == habit.Id && (c.Schedule == HabitSchedule.General) != isGeneral
                && !(c.IsCompleted && c.Schedule is HabitSchedule.OneTime or HabitSchedule.General))
            ? Result.Failure(ErrorMessages.GeneralMismatchWithChildren)
            : Result.Success();
    }

    public static Result<HabitUpdateParams> ResolveSingleUpdate(Habit habit, BulkHabitChanges changes, DateOnly today) =>
        ResolveUpdate(habit, changes, today, single: true);

    public static Result<HabitUpdateParams> ResolveUpdate(Habit habit, BulkHabitChanges changes, DateOnly today, bool single = false)
    {
        var dueTime = changes.HasDueTime ? changes.DueTime : habit.DueTime;
        var (reminderTimes, scheduledReminders) = ReminderStoreNormalizer.NormalizeForUpdate(
            dueTime,
            habit.DueTime,
            changes.HasReminderTimes ? changes.ReminderTimes?.ToList() ?? [] : null,
            changes.HasScheduledReminders ? changes.ScheduledReminders?.ToList() ?? [] : null,
            habit.ReminderTimes,
            habit.ScheduledReminders);

        var (frequencyUnit, frequencyQuantity, intervalWeeks, days) = ResolveCadence(habit, changes, single);
        var schedule = LegacyHabitSchedule.Resolve(
            changes.HasIsGeneral ? changes.IsGeneral : habit.Schedule == HabitSchedule.General,
            changes.HasIsFlexible ? changes.IsFlexible : habit.Schedule == HabitSchedule.Flexible && !IsWeekdayRule(changes),
            frequencyUnit, frequencyQuantity, changes.HasIsBadHabit ? changes.IsBadHabit : habit.IsBadHabit,
            days, intervalWeeks);
        if (schedule.IsFailure)
            return schedule.PropagateError<HabitUpdateParams>();

        changes = FoldOneTimeStartDate(schedule.Value, changes);

        return Result.Success(ApplyExtendedFields(new HabitUpdateParams(schedule.Value,
            changes.HasTitle ? changes.Title ?? habit.Title : habit.Title,
            changes.HasDescription ? changes.Description : habit.Description,
            frequencyUnit,
            frequencyQuantity,
            days,
            changes.HasIsBadHabit ? changes.IsBadHabit : habit.IsBadHabit,
            changes.HasDueDate ? changes.DueDate : habit.NextDueDate,
            DueTime: dueTime,
            DueEndTime: habit.DueEndTime,
            ReminderEnabled: changes.HasReminderEnabled ? changes.ReminderEnabled : null,
            ReminderTimes: reminderTimes,
            ChecklistItems: changes.HasChecklistItems ? changes.ChecklistItems : null,
            EndDate: changes.HasEndDate ? changes.EndDate : null,
            ClearEndDate: changes.HasEndDate && changes.EndDate is null,
            ScheduledReminders: scheduledReminders,
            Emoji: changes.HasEmoji ? changes.Emoji : habit.Emoji,
            UserToday: today,
            IntervalWeeks: intervalWeeks), changes, habit.Schedule));
    }

    /// <summary>
    /// Daily with named weekdays is one complete rule, so it replaces a flexible window:
    /// https://datatracker.ietf.org/doc/html/rfc5545#section-3.3.10
    /// </summary>
    private static bool IsWeekdayRule(BulkHabitChanges changes) =>
        changes is { FrequencyUnit: FrequencyUnit.Day, FrequencyQuantity: 1, Days.Count: > 0 };

    private static BulkHabitChanges FoldOneTimeStartDate(HabitSchedule schedule, BulkHabitChanges changes)
    {
        if (schedule != HabitSchedule.OneTime || changes.StartDate is null)
            return changes;
        var (start, due) = OneTimeStartDate.Fold(changes.StartDate, changes.HasDueDate ? changes.DueDate : null);
        return start is null
            ? changes with { HasStartDate = false, StartDate = null, HasDueDate = true, DueDate = due }
            : changes;
    }

    /// <summary>
    /// The week interval of an update that names none, or that sends the stored one again, as the phone app from before the
    /// redesign does with each edit. A change to monthly or yearly drops it, because a kept interval skips each month or
    /// year whose day falls in an inactive week.
    /// </summary>
    internal static int? KeptIntervalWeeks(Habit habit, FrequencyUnit? frequencyUnit) =>
        frequencyUnit != habit.FrequencyUnit && frequencyUnit is FrequencyUnit.Month or FrequencyUnit.Year
            ? null
            : habit.IntervalWeeks;

    private static (FrequencyUnit? Unit, int? Quantity, int? Interval, IReadOnlyList<DayOfWeek>? Days)
        ResolveCadence(Habit habit, BulkHabitChanges changes, bool single)
    {
        var frequencyUnit = changes.HasFrequencyUnit ? changes.FrequencyUnit : habit.FrequencyUnit;
        var frequencyQuantity = changes.HasFrequencyQuantity
            ? single ? changes.FrequencyQuantity ?? habit.FrequencyQuantity : changes.FrequencyQuantity : habit.FrequencyQuantity;
        var keptIntervalWeeks = KeptIntervalWeeks(habit, frequencyUnit);
        var intervalWeeks = changes.HasIntervalWeeks
            ? single ? changes.IntervalWeeks ?? keptIntervalWeeks : changes.IntervalWeeks : keptIntervalWeeks;
        var days = !single && changes.HasIsFlexible && changes.IsFlexible ? []
            : changes.HasDays ? changes.Days : habit.Days.ToList();
        return (frequencyUnit, frequencyQuantity, intervalWeeks, days);
    }

    private static HabitUpdateParams ApplyExtendedFields(
        HabitUpdateParams update, BulkHabitChanges changes, HabitSchedule currentSchedule) => update with
        {
            DueEndTime = changes.HasDueEndTime ? changes.DueEndTime : update.DueEndTime,
            ResetCompletion = changes.HasIsGeneral && changes.IsGeneral && currentSchedule != HabitSchedule.General,
            SlipAlertEnabled = changes.HasSlipAlertEnabled ? changes.SlipAlertEnabled : null,
            RelativeReminders = changes.HasRelativeReminders ? changes.RelativeReminders ?? [] : null,
            StartDate = changes.HasStartDate ? changes.StartDate : null,
            MonthDays = changes.HasMonthDays ? changes.MonthDays ?? [] : null,
            RepeatReminder = changes.HasRepeatReminder ? changes.RepeatReminder : null,
            ClearRepeatReminder = changes.HasRepeatReminder && changes.RepeatReminder is null
        };

}
