using FluentValidation;
using Orbit.Application.Gamification.Commands;

namespace Orbit.Application.Gamification.Validators;

public class GrantCleanDayAchievementCommandValidator : AbstractValidator<GrantCleanDayAchievementCommand>
{
    public GrantCleanDayAchievementCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
    }
}
