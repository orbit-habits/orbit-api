using System.Globalization;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat;

/// <summary>
/// What a refused change gives back: the model gets the field and the valid shape of a schedule rule, so it corrects
/// the call: https://platform.claude.com/docs/en/agents-and-tools/tool-use/handle-tool-calls
/// The person reads only what they must change, or that the fault is ours.
/// </summary>
internal static class RefusalRepairs
{
    private static readonly Dictionary<string, string> Fields = new(StringComparer.Ordinal)
    {
        [DomainErrors.DaysRequireQuantityOne.Code] = "days",
        [ValidationErrorCodes.DaysDailyOnly] = "days",
        [DomainErrors.FlexibleHasDays.Code] = "days",
        [DomainErrors.FlexibleNeedsFrequencyUnit.Code] = "frequency_unit",
        [DomainErrors.RecurrenceScheduleUnsatisfiable.Code] = "frequency_unit",
        [DomainErrors.GeneralHabitHasFrequency.Code] = "frequency_unit",
        [DomainErrors.GeneralHabitIsBadHabit.Code] = "is_bad_habit",
        [DomainErrors.FrequencyQuantityInvalid.Code] = "frequency_quantity",
        [DomainErrors.IntervalWeeksInvalid.Code] = "interval_weeks",
        [DomainErrors.MonthDaysInvalid.Code] = "month_days",
        [DomainErrors.MonthDaysRequireMonth.Code] = "month_days",
        [DomainErrors.InvalidStartDate.Code] = "start_date",
        [DomainErrors.GeneralHabitHasStartDate.Code] = "start_date",
        [DomainErrors.OneTimeTaskHasStartDate.Code] = "start_date",
        [DomainErrors.EndDateBeforeStartDate.Code] = "end_date",
        [DomainErrors.GeneralHabitHasEndDate.Code] = "end_date",
        [DomainErrors.OneTimeTaskHasEndDate.Code] = "end_date",
        [DomainErrors.EndTimeBeforeStartTime.Code] = "due_end_time",
        [DomainErrors.MaxScheduledReminders.Code] = "scheduled_reminders",
        [DomainErrors.DuplicateScheduledReminders.Code] = "scheduled_reminders",
        [DomainErrors.InvalidScheduledReminderWhen.Code] = "scheduled_reminders",
        [DomainErrors.MaxReminderTimes.Code] = "reminder_times",
        [DomainErrors.ReminderTimeOutOfRange.Code] = "reminder_times",
        [DomainErrors.DuplicateReminderTimes.Code] = "reminder_times",
        [DomainErrors.InvalidRelativeReminders.Code] = "relative_reminders",
        [DomainErrors.EmojiTooLong.Code] = "emoji"
    };

    /// <summary>The limits that only the person can settle, each with the values that its copy takes.</summary>
    private static readonly Dictionary<string, object?[]> PersonLimits = new(StringComparer.Ordinal)
    {
        [DomainErrors.EndTimeBeforeStartTime.Code] = [],
        [DomainErrors.EndDateBeforeStartDate.Code] = [],
        [DomainErrors.IntervalWeeksInvalid.Code] = [],
        [DomainErrors.ChecklistItemTooLong.Code] = [],
        [DomainErrors.ChecklistFull.Code] = [],
        [DomainErrors.MaxScheduledReminders.Code] = [DomainConstants.MaxScheduledReminders],
        [DomainErrors.MaxReminderTimes.Code] = [DomainConstants.MaxReminderTimes],
        [DomainErrors.ReminderTimeOutOfRange.Code] = [DomainConstants.MaxReminderMinutesBefore],
        [ErrorCodes.MaxTagsPerHabit] = [AppConstants.MaxTagsPerHabit],
        [ValidationErrorCodes.ChecklistItemLength] = [],
        [ValidationErrorCodes.ChecklistItemLimit] = [],
        [ValidationErrorCodes.ScheduledReminderLimit] = [],
        [ValidationErrorCodes.ReminderTimeLimit] = [],
        [ValidationErrorCodes.HabitTagLimit] = []
    };

    internal static ChangeError Of(string changeId, string code, string message)
    {
        if (!Fields.TryGetValue(code, out var field))
            return new(changeId, ChatToolArgumentCheck.FirstWrongPath(message), code, message);
        var shape = field == "days" ? HabitModelInstructions.WeekdayShape : HabitModelInstructions.ScheduleShape;
        return new(changeId, field, code, string.Create(CultureInfo.InvariantCulture, $"{message} {shape}"));
    }

    /// <summary>
    /// The answer of a turn that holds nothing. It says what to change when every failure is a limit that the person
    /// must settle, and otherwise that the fault is ours.
    /// </summary>
    internal static string Answer(IReadOnlyCollection<string?> codes, bool keepsEarlier, bool isPortuguese)
    {
        var changes = codes.Select(code => code is not null && PersonLimits.TryGetValue(code, out var values)
            && ErrorCopy.TryResolve(code, isPortuguese, values, out var copy) ? copy : null).Distinct().ToArray();
        var suffix = keepsEarlier ? "EarlierKept" : string.Empty;
        return changes.Length > 0 && changes.All(change => change is not null)
            ? string.Format(CultureInfo.InvariantCulture, ErrorCopy.Resolve("chat.answer.changeNeeded" + suffix, isPortuguese),
                string.Join(' ', changes))
            : ErrorCopy.Resolve("chat.answer.serverError" + suffix, isPortuguese);
    }
}
