using System.Linq.Expressions;
using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Tags.Commands;

namespace Orbit.Application.Tags.Validators;

/// <summary>Refuses a bulk tag call with no items or more than <see cref="AppConstants.MaxBulkOperationSize"/> items, before any write.</summary>
public abstract class BulkTagCommandValidatorBase<TCommand, TItem> : AbstractValidator<TCommand>
{
    protected BulkTagCommandValidatorBase(
        Expression<Func<TCommand, Guid>> userId,
        Expression<Func<TCommand, IReadOnlyList<TItem>>> items)
    {
        RuleFor(userId).NotEmpty();
        RuleFor(items)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkItemsRequired);
        RuleFor(items)
            .Must(list => list is null || list.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkTagItemsLimit);
    }
}

public class BulkCreateTagsCommandValidator()
    : BulkTagCommandValidatorBase<BulkCreateTagsCommand, BulkCreateTagItem>(c => c.UserId, c => c.Items);

public class BulkUpdateTagsCommandValidator()
    : BulkTagCommandValidatorBase<BulkUpdateTagsCommand, BulkUpdateTagItem>(c => c.UserId, c => c.Items);
