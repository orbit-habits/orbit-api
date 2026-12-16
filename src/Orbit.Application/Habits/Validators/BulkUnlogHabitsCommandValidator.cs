using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkUnlogHabitsCommandValidator
    : BulkHabitCommandValidatorBase<BulkUnlogHabitsCommand, BulkUnlogItem>
{
    public BulkUnlogHabitsCommandValidator()
        : base(ValidationErrorCodes.BulkUnlogLimit)
    {
    }
}
