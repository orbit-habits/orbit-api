using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkUndoSkipHabitsCommandValidator
    : BulkHabitCommandValidatorBase<BulkUndoSkipHabitsCommand, BulkUndoSkipItem>
{
    public BulkUndoSkipHabitsCommandValidator()
        : base(ValidationErrorCodes.BulkUndoSkipLimit)
    {
    }
}
