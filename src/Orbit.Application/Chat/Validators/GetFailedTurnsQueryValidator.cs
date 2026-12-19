using FluentValidation;
using Orbit.Application.Chat.Queries;

namespace Orbit.Application.Chat.Validators;

public sealed class GetFailedTurnsQueryValidator : AbstractValidator<GetFailedTurnsQuery>
{
    public GetFailedTurnsQueryValidator() => RuleFor(request => request.After).NotEmpty();
}
