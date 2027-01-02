using FluentValidation;
using Orbit.Application.Profile.Commands;

namespace Orbit.Application.Profile.Validators;

public class SetShowGeneralOnTodayCommandValidator : AbstractValidator<SetShowGeneralOnTodayCommand>
{
    public SetShowGeneralOnTodayCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
    }
}
