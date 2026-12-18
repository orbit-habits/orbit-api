using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;

namespace Orbit.Application.Goals.Validators;

public static class BulkGoalRules
{
    /// <summary>Refuses an empty list and a list above the bulk maximum, whole, before any write.</summary>
    public static IRuleBuilderOptions<T, IReadOnlyList<TItem>> MustFitBulkCall<T, TItem>(
        this IRuleBuilder<T, IReadOnlyList<TItem>> rule) =>
        rule.NotEmpty().WithCopy(ValidationErrorCodes.BulkItemsRequired)
            .Must(items => items.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkGoalLimit);
}

public class BulkCreateGoalsCommandValidator : AbstractValidator<BulkCreateGoalsCommand>
{
    public BulkCreateGoalsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Items).MustFitBulkCall();
    }
}

public class BulkUpdateGoalsCommandValidator : AbstractValidator<BulkUpdateGoalsCommand>
{
    public BulkUpdateGoalsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Items).MustFitBulkCall();
    }
}

public class BulkDeleteGoalsCommandValidator : AbstractValidator<BulkDeleteGoalsCommand>
{
    public BulkDeleteGoalsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.GoalIds).MustFitBulkCall();
        RuleForEach(x => x.GoalIds).NotEmpty().WithCopy(ValidationErrorCodes.GoalIdRequired);
    }
}

public class BulkRestoreGoalsCommandValidator : AbstractValidator<BulkRestoreGoalsCommand>
{
    public BulkRestoreGoalsCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.GoalIds).MustFitBulkCall();
        RuleForEach(x => x.GoalIds).NotEmpty().WithCopy(ValidationErrorCodes.GoalIdRequired);
    }
}
