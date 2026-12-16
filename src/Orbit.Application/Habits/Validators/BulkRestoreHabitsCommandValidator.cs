using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;

namespace Orbit.Application.Habits.Validators;

public class BulkRestoreHabitsCommandValidator : AbstractValidator<BulkRestoreHabitsCommand>
{
    public BulkRestoreHabitsCommandValidator()
    {
        RuleFor(x => x.UserId)
            .NotEmpty();

        RuleFor(x => x.HabitIds)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkHabitIdsRequired)
            .Must(ids => ids is null || ids.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkRestoreHabitLimit);

        RuleForEach(x => x.HabitIds)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.HabitIdRequired);
    }
}
