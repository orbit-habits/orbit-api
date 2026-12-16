using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkDuplicateHabitsCommandValidator
    : BulkHabitCommandValidatorBase<BulkDuplicateHabitsCommand, BulkDuplicateItem>
{
    public BulkDuplicateHabitsCommandValidator() : base(ValidationErrorCodes.BulkDuplicateLimit)
    {
    }
}
