using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;

namespace Orbit.Application.Goals.Validators;

public class ReorderGoalsCommandValidator : AbstractValidator<ReorderGoalsCommand>
{
    public ReorderGoalsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Positions).NotEmpty();
        RuleFor(x => x.Positions)
            .Must(positions => positions is null || positions.Select(p => p.GoalId).Distinct().Count() == positions.Count)
            .WithCopy(ValidationErrorCodes.GoalPositionsUnique);
    }
}
