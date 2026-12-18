using FluentValidation;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Common;

namespace Orbit.Application.Calendar.Validators;

public class DismissCalendarSuggestionsCommandValidator : AbstractValidator<DismissCalendarSuggestionsCommand>
{
    public DismissCalendarSuggestionsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();

        RuleFor(x => x.SuggestionIds)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkSuggestionIdsRequired)
            .Must(ids => ids.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkDismissSuggestionLimit);

        RuleForEach(x => x.SuggestionIds).NotEmpty();
    }
}
