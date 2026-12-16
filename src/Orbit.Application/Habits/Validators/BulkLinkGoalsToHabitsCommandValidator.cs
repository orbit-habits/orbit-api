using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkLinkGoalsToHabitsCommandValidator
    : BulkHabitCommandValidatorBase<BulkLinkGoalsToHabitsCommand, BulkLinkGoalsItem>
{
    public BulkLinkGoalsToHabitsCommandValidator() : base(ValidationErrorCodes.BulkLinkGoalsLimit)
    {
    }
}
