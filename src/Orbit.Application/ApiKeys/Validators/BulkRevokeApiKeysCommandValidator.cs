using FluentValidation;
using Orbit.Application.ApiKeys.Commands;
using Orbit.Application.Common;

namespace Orbit.Application.ApiKeys.Validators;

public class BulkRevokeApiKeysCommandValidator : AbstractValidator<BulkRevokeApiKeysCommand>
{
    public BulkRevokeApiKeysCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();

        RuleFor(x => x.KeyIds)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkApiKeyIdsRequired)
            .Must(ids => ids.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkApiKeyLimit);

        RuleForEach(x => x.KeyIds).NotEmpty();
    }
}
