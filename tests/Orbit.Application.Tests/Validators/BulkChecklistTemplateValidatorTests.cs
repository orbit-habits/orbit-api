using FluentAssertions;
using FluentValidation.TestHelper;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.ChecklistTemplates.Validators;
using Orbit.Application.Common;

namespace Orbit.Application.Tests.Validators;

public class BulkChecklistTemplateValidatorTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    [Theory]
    [InlineData(0, ValidationErrorCodes.BulkItemsRequired)]
    [InlineData(100, null)]
    [InlineData(101, ValidationErrorCodes.BulkTemplateLimit)]
    public void EveryCommand_AcceptsUpToTheMaximumAndRefusesAnEmptyOrLongListWhole(int count, string? code)
    {
        var results = new[]
        {
            new BulkCreateChecklistTemplatesCommandValidator().TestValidate(new BulkCreateChecklistTemplatesCommand(UserId,
                [.. Enumerable.Range(0, count).Select(i => new BulkTemplateCreateItem($"T{i}", ["a"]))])).Errors,
            new BulkUpdateChecklistTemplatesCommandValidator().TestValidate(new BulkUpdateChecklistTemplatesCommand(UserId,
                [.. Enumerable.Range(0, count).Select(_ => new BulkTemplateUpdateItem(Guid.NewGuid(), "N"))])).Errors,
            new BulkDeleteChecklistTemplatesCommandValidator().TestValidate(new BulkDeleteChecklistTemplatesCommand(UserId,
                [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())])).Errors
        };

        foreach (var errors in results)
            errors.Select(error => error.ErrorCode).Should().Equal(code is null ? [] : [code]);
    }
}
