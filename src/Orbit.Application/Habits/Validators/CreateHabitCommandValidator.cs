using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class CreateHabitCommandValidator : AbstractValidator<CreateHabitCommand>
{
    public CreateHabitCommandValidator()
    {
        SharedHabitRules.AddRepeatReminderRules(RuleFor(x => x.Options != null ? x.Options.RepeatReminder : null));
        RuleFor(x => x.UserId)
            .NotEmpty();

        SharedHabitRules.AddTitleRules(RuleFor(x => x.Title));
        SharedHabitRules.AddPolarityRules(this, x => x.Title, x => x.IsBadHabit);

        SharedHabitRules.AddDescriptionRules(RuleFor(x => x.Description));

        SharedHabitRules.AddEmojiRules(RuleFor(x => x.Emoji));

        SharedHabitRules.AddChecklistItemRules(RuleFor(x => x.Options != null ? x.Options.ChecklistItems : null));

        RuleFor(x => x.FrequencyQuantity)
            .GreaterThan(0)
            .WithFieldCopy(ValidationCopyKeys.FrequencyPositive)
            .When(x => x.FrequencyQuantity is not null);

        RuleFor(x => x.FrequencyQuantity)
            .NotNull()
            .WithCopy(ValidationErrorCodes.FrequencyQuantityRequired)
            .When(x => x.FrequencyUnit is not null);

        SharedHabitRules.AddIntervalWeeksRules(RuleFor(x => x.IntervalWeeks));
        RuleFor(x => x.SubHabits)
            .Must(subs => subs is null || subs.Count <= AppConstants.MaxSubHabits)
            .WithCopy(ValidationErrorCodes.SubHabitLimit);

        RuleForEach(x => x.SubHabits)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.SubHabitTitleRequired)
            .MaximumLength(AppConstants.MaxHabitTitleLength)
            .WithCopy(ValidationErrorCodes.SubHabitTitleLength);

        SharedHabitRules.AddCreateScheduleRules(this, new SharedHabitRules.CreateScheduleSelectors<CreateHabitCommand>(
            x => x.FrequencyUnit, x => x.FrequencyQuantity, x => x.Options != null ? x.Options.Days : null,
            x => x.MonthDays, x => x.StartDate, x => x.Options != null ? x.Options.EndDate : null, x => x.DueDate,
            x => x.Options != null && x.Options.IsFlexible, x => x.IsGeneral, x => x.IsBadHabit,
            x => x.Options != null ? x.Options.ScheduledReminders : null,
            x => x.Options != null ? x.Options.ReminderTimes : null), isRoot: true);
        SharedHabitRules.AddRelativeReminderRules(RuleFor(x => x.Options != null ? x.Options.RelativeReminders : null));

        SharedHabitRules.AddGoalIdsRules(this, x => x.GoalIds);
        SharedHabitRules.AddTagIdsRules(this, x => x.TagIds);
    }
}
