using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public sealed class BulkUpdateHabitsCommandValidator : AbstractValidator<BulkUpdateHabitsCommand>
{
    public BulkUpdateHabitsCommandValidator()
    {
        SharedHabitRules.AddRepeatReminderRules(RuleFor(x => x.Changes.RepeatReminder));
        RuleFor(command => command.UserId).NotEmpty();
        RuleFor(command => command.Filter)
            .Must(filter => filter.HasSelector)
            .WithCopy(ValidationErrorCodes.BulkFilterRequired);
        RuleFor(command => command.Changes)
            .Must(changes => changes.HasAnyChange)
            .WithCopy(ValidationErrorCodes.BulkChangesRequired)
            .When(command => command.Items is null && !command.ForItem);
        When(command => command.Items is not null, () =>
        {
            RuleFor(command => command.Items)
                .NotEmpty()
                .WithCopy(ValidationErrorCodes.BulkItemsRequired);
            RuleFor(command => command.Items)
                .Must(items => items!.Count <= AppConstants.MaxBulkOperationSize)
                .WithCopy(ValidationErrorCodes.BulkUpdateLimit);
            RuleFor(command => command.Items)
                .Must(items => items!.Select(item => item.HabitId).Distinct().Count() == items!.Count)
                .WithCopy(ValidationErrorCodes.BulkItemsUnique);
            RuleForEach(command => command.Items).Custom((item, context) =>
            {
                if (!item.HasAnyChange)
                {
                    context.AddFailure(nameof(BulkUpdateHabitsCommand.Items), ErrorCopy.English(ValidationErrorCodes.BulkChangesRequired));
                    return;
                }
                var oneItem = new BulkUpdateHabitsCommand(context.InstanceToValidate.UserId,
                    new BulkHabitFilter(false, [item.HabitId], IncludeCompleted: true), item.Changes)
                { ForItem = true };
                foreach (var failure in Validate(oneItem).Errors)
                    context.AddFailure(failure);
            });
        });
        RuleFor(command => command.Changes.Title)
            .NotEmpty()
            .MaximumLength(AppConstants.MaxHabitTitleLength)
            .When(command => command.Changes.HasTitle);
        RuleFor(command => command.Changes.Description)
            .MaximumLength(AppConstants.MaxHabitDescriptionLength)
            .When(command => command.Changes.HasDescription);
        RuleFor(command => command.Changes.Emoji)
            .MaximumLength(AppConstants.MaxHabitEmojiLength)
            .When(command => command.Changes.HasEmoji);
        RuleFor(command => command.Changes.FrequencyQuantity)
            .GreaterThan(0)
            .When(command => command.Changes.HasFrequencyQuantity && command.Changes.FrequencyQuantity.HasValue);
        RuleFor(command => command.Changes)
            .Must(HaveValidCadenceChange)
            .WithCopy(ValidationErrorCodes.RecurringQuantityPositive);
        RuleFor(command => command.Changes.IntervalWeeks)
            .InclusiveBetween(1, AppConstants.MaxIntervalWeeks)
            .When(command => command.Changes.HasIntervalWeeks && command.Changes.IntervalWeeks.HasValue);
        SharedHabitRules.AddMonthDaysRangeRules(RuleFor(command => command.Changes.MonthDays), allowEmpty: true);
        SharedHabitRules.AddReminderTimesRules(RuleFor(command => command.Changes.ReminderTimes));
        SharedHabitRules.AddChecklistItemRules(RuleFor(command => command.Changes.ChecklistItems));
        SharedHabitRules.AddRelativeReminderRules(RuleFor(command => command.Changes.RelativeReminders));
        SharedHabitRules.AddScheduledReminderRules(RuleFor(command => command.Changes.ScheduledReminders));
    }

    private static bool HaveValidCadenceChange(BulkHabitChanges changes)
    {
        if (changes.HasFrequencyUnit && changes.FrequencyUnit is not null)
            return changes.HasFrequencyQuantity && changes.FrequencyQuantity is > 0;

        return !changes.HasFrequencyQuantity
            || changes.FrequencyQuantity is not null
            || changes.HasFrequencyUnit && changes.FrequencyUnit is null;
    }
}
