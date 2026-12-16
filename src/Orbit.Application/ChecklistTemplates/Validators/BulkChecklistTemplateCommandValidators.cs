using FluentValidation;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.Common;

namespace Orbit.Application.ChecklistTemplates.Validators;

public class BulkCreateChecklistTemplatesCommandValidator : AbstractValidator<BulkCreateChecklistTemplatesCommand>
{
    public BulkCreateChecklistTemplatesCommandValidator() => RuleFor(x => x.Templates).AddBulkTemplateListRules();
}

public class BulkUpdateChecklistTemplatesCommandValidator : AbstractValidator<BulkUpdateChecklistTemplatesCommand>
{
    public BulkUpdateChecklistTemplatesCommandValidator() => RuleFor(x => x.Templates).AddBulkTemplateListRules();
}

public class BulkDeleteChecklistTemplatesCommandValidator : AbstractValidator<BulkDeleteChecklistTemplatesCommand>
{
    public BulkDeleteChecklistTemplatesCommandValidator() => RuleFor(x => x.TemplateIds).AddBulkTemplateListRules();
}

internal static class BulkChecklistTemplateRules
{
    public static void AddBulkTemplateListRules<T, TItem>(this IRuleBuilder<T, IReadOnlyList<TItem>> rule) =>
        rule.NotEmpty().WithCopy(ValidationErrorCodes.BulkItemsRequired)
            .Must(items => items.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkTemplateLimit);
}
