using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkSkipHabitsCommandValidator
    : BulkHabitCommandValidatorBase<BulkSkipHabitsCommand, BulkSkipItem>
{
    public BulkSkipHabitsCommandValidator()
        : base(ValidationErrorCodes.BulkSkipLimit)
    {
        RuleForEach(x => x.Items).ChildRules(item => item.RuleFor(i => i.SkipId).NotEqual(Guid.Empty).When(i => i.SkipId.HasValue));
    }
}
