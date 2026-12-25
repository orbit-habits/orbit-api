using System.Linq.Expressions;
using FluentValidation;
using Orbit.Application.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Habits.Validators;

public static class SharedHabitRules
{
    /// <summary>The fields of a create request that the schedule rules read, whatever the shape of the request is.</summary>
    public sealed record CreateScheduleSelectors<T>(
        Expression<Func<T, FrequencyUnit?>> FrequencyUnit,
        Expression<Func<T, int?>> FrequencyQuantity,
        Expression<Func<T, IReadOnlyList<DayOfWeek>?>> Days,
        Expression<Func<T, IReadOnlyList<int>?>> MonthDays,
        Expression<Func<T, DateOnly?>> StartDate,
        Expression<Func<T, DateOnly?>> EndDate,
        Func<T, DateOnly?> DueDate,
        Func<T, bool> IsFlexible,
        Func<T, bool> IsGeneral,
        Expression<Func<T, bool>> IsBadHabit,
        Expression<Func<T, IReadOnlyList<ScheduledReminderTime>?>> ScheduledReminders,
        Expression<Func<T, IReadOnlyList<int>?>> ReminderTimes);

    /// <summary>
    /// The schedule rules that every create of a habit keeps: one method for the single create command and for each item
    /// of a bulk create. A child (<paramref name="isRoot"/> false) can take its cadence from its parent, so only the rules
    /// that need no effective cadence apply to it, and the domain guard checks the rest.
    /// </summary>
    public static void AddCreateScheduleRules<T>(AbstractValidator<T> validator, CreateScheduleSelectors<T> fields, bool isRoot)
    {
        AddScheduledReminderRules(validator.RuleFor(fields.ScheduledReminders));
        AddReminderTimesRules(validator.RuleFor(fields.ReminderTimes));
        if (!isRoot)
        {
            AddMonthDaysRangeRules(validator.RuleFor(fields.MonthDays), allowEmpty: false);
            return;
        }

        var unit = fields.FrequencyUnit.Compile();
        var days = fields.Days.Compile();
        var endDate = fields.EndDate.Compile();
        AddStartDateRules(validator, fields.StartDate, fields.DueDate, fields.IsGeneral, unit);
        validator.RuleFor(fields.StartDate)
            .Must((command, date) => !date.HasValue || endDate(command) is not { } end || end >= date.Value)
            .WithCopy(ValidationErrorCodes.DateRangeOrderLower);
        AddMonthDaysRules(validator, fields.MonthDays, unit, fields.IsFlexible, days, allowEmpty: false);
        AddDaysRules(validator, fields.Days, fields.FrequencyQuantity.Compile(), unit, fields.IsFlexible);
        AddOneTimeTaskEndDateRules(validator, fields.EndDate, unit);
        AddGeneralHabitRules(validator, fields.IsGeneral, fields.FrequencyUnit, fields.FrequencyQuantity, fields.Days);
        validator.RuleFor(fields.IsBadHabit)
            .Equal(false)
            .When(fields.IsGeneral)
            .WithCopy(ValidationErrorCodes.GeneralHabitNotBad);
    }

    public static void AddRepeatReminderRules<T>(IRuleBuilder<T, RepeatReminderOptions?> rule) =>
        rule.Must(repeat => repeat is null || repeat.IsValid())
            .WithCopy(Orbit.Domain.Common.DomainErrors.InvalidRepeatReminder.Code);

    public static void AddTitleRules<T>(
        IRuleBuilder<T, string> rule,
        string? requiredCode = null,
        string? maximumLengthCode = null)
    {
        var requiredRule = rule.NotEmpty();
        if (requiredCode is not null)
            requiredRule.WithCopy(requiredCode);
        else
            requiredRule.WithFieldCopy(ValidationCopyKeys.HabitTitleRequired);

        var lengthRule = requiredRule.MaximumLength(AppConstants.MaxHabitTitleLength);
        if (maximumLengthCode is not null)
            lengthRule.WithCopy(maximumLengthCode);
        else
            lengthRule.WithFieldCopy(ValidationCopyKeys.HabitTitleLength);
    }

    public static void AddPolarityRules<T>(AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, string>> title, Func<T, bool> isBadHabit)
    {
        validator.RuleFor(title)
            .Must((item, name) => Domain.Entities.HabitSemantics.ValidatePolarity(name, isBadHabit(item)) is null)
            .WithMessage(Domain.Common.DomainErrors.BadHabitNegatedName.Message)
            .WithErrorCode(Domain.Common.DomainErrors.BadHabitNegatedName.Code);
    }

    public static void AddDescriptionRules<T>(IRuleBuilder<T, string?> rule, bool isChild = false)
    {
        rule.MaximumLength(AppConstants.MaxHabitDescriptionLength)
            .WithFieldCopy(isChild ? ValidationCopyKeys.SubHabitDescriptionLength : ValidationCopyKeys.HabitDescriptionLength);
    }

    public static void AddEmojiRules<T>(IRuleBuilder<T, string?> rule, bool isChild = false)
    {
        rule.MaximumLength(AppConstants.MaxHabitEmojiLength)
            .WithFieldCopy(isChild ? ValidationCopyKeys.SubHabitEmojiLength : ValidationCopyKeys.HabitEmojiLength);
    }

    public static void AddChecklistItemRules<T>(IRuleBuilder<T, IReadOnlyList<ChecklistItem>?> rule)
    {
        rule.Must(items => items is null || items.All(i => i.Text.Length <= AppConstants.MaxChecklistItemTextLength))
            .WithCopy(ValidationErrorCodes.ChecklistItemLength);
        rule.Must(items => items is null || items.Count <= AppConstants.MaxChecklistItems)
            .WithCopy(ValidationErrorCodes.ChecklistItemLimit);
    }

    /// <summary>
    /// A quantity is positive. A habit with a unit also needs a quantity, except a child, which can take its cadence
    /// from its parent: it leaves <paramref name="requiredWithUnit"/> null.
    /// </summary>
    public static void AddFrequencyQuantityRules<T>(
        AbstractValidator<T> validator,
        Expression<Func<T, int?>> quantity,
        Func<T, FrequencyUnit?>? requiredWithUnit = null)
    {
        validator.RuleFor(quantity)
            .GreaterThan(0)
            .WithFieldCopy(ValidationCopyKeys.FrequencyPositive);

        if (requiredWithUnit is not null)
            validator.RuleFor(quantity)
                .NotNull()
                .WithCopy(ValidationErrorCodes.FrequencyQuantityRequired)
                .When(item => requiredWithUnit(item) is not null);
    }

    public static void AddIntervalWeeksRules<T>(IRuleBuilder<T, int?> rule)
    {
        rule.InclusiveBetween(1, AppConstants.MaxIntervalWeeks);
    }

    /// <summary>
    /// Month days are distinct days from 1 to 31 on a monthly, non-flexible habit with no weekdays.
    /// An empty list is valid only where it clears stored days (<paramref name="allowEmpty"/>).
    /// </summary>
    public static void AddMonthDaysRules<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<int>?>> monthDaysExpr,
        Func<T, Domain.Enums.FrequencyUnit?> freqUnit,
        Func<T, bool> isFlexible,
        Func<T, IReadOnlyList<System.DayOfWeek>?> days,
        bool allowEmpty)
    {
        AddMonthDaysRangeRules(validator.RuleFor(monthDaysExpr), allowEmpty);

        validator.RuleFor(monthDaysExpr)
            .Must((command, monthDays) => monthDays is not { Count: > 0 }
                || (freqUnit(command) == Domain.Enums.FrequencyUnit.Month && !isFlexible(command)
                    && days(command) is not { Count: > 0 }))
            .WithCopy(Domain.Common.DomainErrors.MonthDaysRequireMonth.Code);
    }

    /// <summary>
    /// The range and duplicate rule alone, for an item whose frequency unit can come from its parent.
    /// The domain guard checks the effective unit.
    /// </summary>
    public static void AddMonthDaysRangeRules<T>(IRuleBuilder<T, IReadOnlyList<int>?> rule, bool allowEmpty)
    {
        rule.Must(monthDays => monthDays is null
                || (monthDays.Count == 0 ? allowEmpty : Domain.Common.MonthDaySchedule.IsValid(monthDays)))
            .WithCopy(Domain.Common.DomainErrors.MonthDaysInvalid.Code);
    }

    public static void AddDaysRules<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<System.DayOfWeek>?>> daysExpr,
        Func<T, int?> freqQty,
        Func<T, Domain.Enums.FrequencyUnit?> freqUnit,
        Func<T, bool> isFlexible)
    {
        validator.RuleFor(daysExpr)
            .Must((command, days) =>
            {
                if (days is null || days.Count == 0) return true;
                if (isFlexible(command)) return true;
                return freqQty(command) == 1 && freqUnit(command) == Domain.Enums.FrequencyUnit.Day;
            })
            .WithCopy(ValidationErrorCodes.DaysDailyOnly);
    }

    /// <summary>
    /// A start date anchors a recurrence. A one-time task has a due date instead, so the error names the field to use.
    /// </summary>
    public static void AddStartDateRules<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, DateOnly?>> startDateExpr,
        Func<T, DateOnly?> dueDate,
        Func<T, bool> isGeneral,
        Func<T, Domain.Enums.FrequencyUnit?> freqUnit)
    {
        validator.RuleFor(startDateExpr)
            .Must(date => date != DateOnly.MinValue)
            .WithCopy(ValidationErrorCodes.CalendarDateValid);
        validator.RuleFor(startDateExpr)
            .Must((command, date) => !date.HasValue || !isGeneral(command))
            .WithCopy(ValidationErrorCodes.StartDateGeneralHabit);

        bool IsOneTimeStart(T command, DateOnly? date) => date.HasValue && !isGeneral(command) && !freqUnit(command).HasValue;
        bool Conflicts(T command, DateOnly? date) => dueDate(command) is { } due && due != date;
        validator.RuleFor(startDateExpr)
            .Must((command, date) => !IsOneTimeStart(command, date) || !Conflicts(command, date))
            .WithCopy(ValidationErrorCodes.StartDateDueDateConflict);
        validator.RuleFor(startDateExpr)
            .Must((command, date) => !IsOneTimeStart(command, date) || Conflicts(command, date))
            .WithCopy(ValidationErrorCodes.StartDateOneTimeTask);
    }

    public static void AddOneTimeTaskEndDateRules<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, DateOnly?>> endDateExpr,
        Func<T, Domain.Enums.FrequencyUnit?> freqUnit)
    {
        validator.RuleFor(endDateExpr)
            .Must((command, endDate) =>
                !endDate.HasValue || freqUnit(command) is not null)
            .WithCopy(ValidationErrorCodes.EndDateRecurringOnly);
    }

    public static void AddGeneralHabitRules<T>(
        AbstractValidator<T> validator,
        Func<T, bool> isGeneral,
        System.Linq.Expressions.Expression<Func<T, Domain.Enums.FrequencyUnit?>> freqUnitExpr,
        System.Linq.Expressions.Expression<Func<T, int?>> freqQtyExpr,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<System.DayOfWeek>?>> daysExpr)
    {
        AddGeneralHabitRulesCore(validator, isGeneral, freqUnitExpr, freqQtyExpr, daysExpr);
    }

    public static void AddGeneralHabitRules<T>(
        AbstractValidator<T> validator,
        Func<T, bool?> isGeneral,
        System.Linq.Expressions.Expression<Func<T, Domain.Enums.FrequencyUnit?>> freqUnitExpr,
        System.Linq.Expressions.Expression<Func<T, int?>> freqQtyExpr,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<System.DayOfWeek>?>> daysExpr)
    {
        AddGeneralHabitRulesCore(validator, x => isGeneral(x) == true, freqUnitExpr, freqQtyExpr, daysExpr);
    }

    public static void AddScheduledReminderRules<T>(IRuleBuilder<T, IReadOnlyList<ScheduledReminderTime>?> rule)
    {
        rule.Must(items => items is null || items.Count <= AppConstants.MaxScheduledReminders)
            .WithCopy(ValidationErrorCodes.ScheduledReminderLimit);

        rule.Must(items => items is null || items.All(sr => Enum.IsDefined(sr.When)))
            .WithCopy(ValidationErrorCodes.ScheduledReminderWhen);

        rule.Must(items =>
            {
                if (items is null) return true;
                var grouped = items.GroupBy(sr => (sr.When, sr.Time));
                return grouped.All(g => g.Count() == 1);
            })
            .WithCopy(ValidationErrorCodes.ScheduledRemindersUnique);
    }

    public static void AddReminderTimesRules<T>(IRuleBuilder<T, IReadOnlyList<int>?> rule)
    {
        rule.Must(times => times is null || times.Count <= AppConstants.MaxReminderTimes)
            .WithCopy(ValidationErrorCodes.ReminderTimeLimit);

        rule.Must(times => times is null || times.All(m => m is >= 0 and <= AppConstants.MaxReminderMinutesBefore))
            .WithCopy(ValidationErrorCodes.ReminderTimeRange);

        rule.Must(times => times is null || times.Distinct().Count() == times.Count)
            .WithCopy(ValidationErrorCodes.ReminderTimesUnique);
    }

    public static void AddRelativeReminderRules<T>(IRuleBuilder<T, IReadOnlyList<RelativeReminderTime>?> rule)
    {
        rule.Must(reminders => reminders is null ||
            (reminders.Count <= AppConstants.MaxRelativeReminders
            && reminders.Distinct().Count() == reminders.Count
            && reminders.All(r => (r.MinutesBefore.HasValue != r.When.HasValue)
                && (r.When.HasValue == r.Time.HasValue)
                && (!r.MinutesBefore.HasValue || r.MinutesBefore.Value is >= -1439 and <= AppConstants.MaxReminderMinutesBefore)
                && (!r.When.HasValue || Enum.IsDefined(r.When.Value)))))
            .WithCopy(ValidationErrorCodes.RelativeRemindersValid);
    }

    public static void AddTagIdsRules<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<Guid>?>> expression)
    {
        validator.RuleFor(expression)
            .Must(ids => ids is null || ids.Distinct().Count() <= AppConstants.MaxTagsPerHabit)
            .WithCopy(ValidationErrorCodes.HabitTagLimit);
    }

    public static void AddGoalIdsRules<T>(
        AbstractValidator<T> validator,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<Guid>?>> expression)
    {
        validator.RuleFor(expression)
            .Must(ids => ids is null || ids.Count <= AppConstants.MaxGoalsPerHabit)
            .WithCopy(ValidationErrorCodes.HabitGoalLimit);
    }

    /// <summary>A read range ends on or after its start and covers at most <see cref="AppConstants.MaxReadRangeDays"/> days.</summary>
    public static void AddReadRangeRules<T>(
        AbstractValidator<T> validator,
        Expression<Func<T, DateOnly>> dateFrom,
        Expression<Func<T, DateOnly>> dateTo)
    {
        var from = dateFrom.Compile();
        var to = dateTo.Compile();
        validator.RuleFor(dateTo)
            .GreaterThanOrEqualTo(dateFrom)
            .WithCopy(ValidationErrorCodes.DateRangeOrderLower);

        validator.RuleFor(query => query)
            .Must(query => to(query).DayNumber - from(query).DayNumber <= AppConstants.MaxReadRangeDays)
            .WithCopy(ValidationErrorCodes.DateRangeLimitShort)
            .When(query => to(query) >= from(query));
    }

    private static void AddGeneralHabitRulesCore<T>(
        AbstractValidator<T> validator,
        Func<T, bool> isGeneralPredicate,
        System.Linq.Expressions.Expression<Func<T, Domain.Enums.FrequencyUnit?>> freqUnitExpr,
        System.Linq.Expressions.Expression<Func<T, int?>> freqQtyExpr,
        System.Linq.Expressions.Expression<Func<T, IReadOnlyList<System.DayOfWeek>?>> daysExpr)
    {
        validator.RuleFor(freqUnitExpr)
            .Null()
            .When(isGeneralPredicate)
            .WithCopy(ValidationErrorCodes.GeneralFrequencyUnitAbsent);

        validator.RuleFor(freqQtyExpr)
            .Null()
            .When(isGeneralPredicate)
            .WithCopy(ValidationErrorCodes.GeneralFrequencyQuantityAbsent);

        validator.RuleFor(daysExpr)
            .Must(days => days is null || days.Count == 0)
            .When(isGeneralPredicate)
            .WithCopy(ValidationErrorCodes.GeneralDaysAbsent);
    }
}
