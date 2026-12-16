using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkUpdateChecklistCommandValidator
    : BulkHabitCommandValidatorBase<BulkUpdateChecklistCommand, BulkChecklistItem>
{
    public BulkUpdateChecklistCommandValidator() : base(ValidationErrorCodes.BulkChecklistLimit)
    {
    }
}
