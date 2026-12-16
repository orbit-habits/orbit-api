using FluentAssertions;
using FluentValidation.TestHelper;
using Orbit.Application.Common;
using Orbit.Application.Tags.Commands;
using Orbit.Application.Tags.Validators;

namespace Orbit.Application.Tests.Validators;

public class BulkTagCommandValidatorTests
{
    private static readonly Guid User = Guid.NewGuid();

    [Fact]
    public void Create_EmptyList_IsRefused()
    {
        var result = new BulkCreateTagsCommandValidator().TestValidate(new BulkCreateTagsCommand(User, []));

        result.ShouldHaveValidationErrorFor(c => c.Items).WithErrorCode(ValidationErrorCodes.BulkItemsRequired);
    }

    [Fact]
    public void Create_100Items_Passes_And_101Items_AreRefusedWhole()
    {
        var validator = new BulkCreateTagsCommandValidator();
        var items = (int count) => Enumerable.Range(0, count).Select(i => new BulkCreateTagItem($"T{i}", "#112233")).ToList();

        validator.TestValidate(new BulkCreateTagsCommand(User, items(AppConstants.MaxBulkOperationSize)))
            .ShouldNotHaveAnyValidationErrors();
        validator.TestValidate(new BulkCreateTagsCommand(User, items(AppConstants.MaxBulkOperationSize + 1)))
            .ShouldHaveValidationErrorFor(c => c.Items).WithErrorCode(ValidationErrorCodes.BulkTagItemsLimit);
    }

    [Fact]
    public void Update_RefusesMoreThan100Items()
    {
        new BulkUpdateTagsCommandValidator().TestValidate(new BulkUpdateTagsCommand(User,
                Enumerable.Range(0, 101).Select(_ => new BulkUpdateTagItem(Guid.NewGuid(), "Name", "#112233")).ToList()))
            .ShouldHaveValidationErrorFor(c => c.Items).WithErrorCode(ValidationErrorCodes.BulkTagItemsLimit);
    }
}
