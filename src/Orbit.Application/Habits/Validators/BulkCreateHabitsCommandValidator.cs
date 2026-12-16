using FluentValidation;
using FluentValidation.Results;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkCreateHabitsCommandValidator : AbstractValidator<BulkCreateHabitsCommand>
{
    public BulkCreateHabitsCommandValidator()
    {
        RuleFor(x => x.UserId)
            .NotEmpty();

        RuleFor(x => x.Habits)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkHabitsRequired)
            .Custom((habits, context) =>
            {
                if (habits is null)
                    return;
                var limits = BulkHabitSubtree.CheckLimits(habits, AppConstants.MaxHabitDepth);
                if (limits.IsFailure)
                    context.AddFailure(new ValidationFailure(nameof(BulkCreateHabitsCommand.Habits), limits.Error)
                    {
                        ErrorCode = limits.ErrorCode
                    });
            });

        RuleForEach(x => x.Habits).SetValidator(new BulkHabitItemValidator(isRoot: true, scheduleRules: false));
    }
}

internal sealed class BulkHabitItemValidator : AbstractValidator<BulkHabitItem>
{
    /// <param name="isRoot">True for an item that a request lists. A child of an item takes false.</param>
    /// <param name="scheduleRules">
    /// True to add the schedule rules of the single create command (see <see cref="SharedHabitRules.AddCreateScheduleRules{T}"/>).
    /// The command validator takes false: a schedule fault of one item fails that item, as the domain guard does, so the other items still write.
    /// </param>
    internal BulkHabitItemValidator(bool isRoot, bool scheduleRules = true)
    {
        SharedHabitRules.AddTitleRules(RuleFor(h => h.Title));
        SharedHabitRules.AddRepeatReminderRules(RuleFor(h => h.RepeatReminder));
        SharedHabitRules.AddPolarityRules(this, x => x.Title, x => x.IsBadHabit);
        SharedHabitRules.AddDescriptionRules(RuleFor(h => h.Description), isChild: !isRoot);
        SharedHabitRules.AddEmojiRules(RuleFor(h => h.Emoji));
        SharedHabitRules.AddChecklistItemRules(RuleFor(h => h.ChecklistItems));

        RuleFor(h => h.SubHabits)
            .Must(children => children is null || children.Count <= AppConstants.MaxSubHabits)
            .WithCopy(ValidationErrorCodes.SubHabitLimit);

        RuleFor(h => h.FrequencyQuantity)
            .GreaterThan(0)
            .WithFieldCopy(ValidationCopyKeys.FrequencyPositive)
            .When(h => h.FrequencyQuantity is not null);

        if (isRoot)
            RuleFor(h => h.FrequencyQuantity)
                .NotNull()
                .WithCopy(ValidationErrorCodes.FrequencyQuantityRequired)
                .When(h => h.FrequencyUnit is not null);

        SharedHabitRules.AddIntervalWeeksRules(RuleFor(h => h.IntervalWeeks));
        if (scheduleRules)
            SharedHabitRules.AddCreateScheduleRules(this, new SharedHabitRules.CreateScheduleSelectors<BulkHabitItem>(
                h => h.FrequencyUnit, h => h.FrequencyQuantity, h => h.Days, h => h.MonthDays, h => h.StartDate,
                h => h.EndDate, h => h.DueDate, h => h.IsFlexible, h => h.IsGeneral, h => h.IsBadHabit,
                h => h.ScheduledReminders, h => h.ReminderTimes), isRoot);
        else
            SharedHabitRules.AddMonthDaysRangeRules(RuleFor(h => h.MonthDays), allowEmpty: false);
        SharedHabitRules.AddRelativeReminderRules(RuleFor(h => h.RelativeReminders));

        SharedHabitRules.AddTagIdsRules(this, h => h.TagIds);
        SharedHabitRules.AddGoalIdsRules(this, h => h.GoalIds);

        RuleFor(h => h.Tags)
            .Must(tags => tags!.Count <= AppConstants.MaxTagsPerHabit)
            .WithCopy(ValidationErrorCodes.BulkTagLimit)
            .When(h => h.Tags is not null);

        RuleForEach(h => h.Tags)
            .MaximumLength(50)
            .WithFieldCopy(ValidationCopyKeys.TagNameLength)
            .When(h => h.Tags is not null);
    }
}
