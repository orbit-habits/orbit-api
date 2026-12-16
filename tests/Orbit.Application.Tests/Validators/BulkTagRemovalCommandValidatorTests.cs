using FluentAssertions;
using FluentValidation.TestHelper;
using Orbit.Application.Common;
using Orbit.Application.Tags.Commands;
using Orbit.Application.Tags.Validators;

namespace Orbit.Application.Tests.Validators;

public class BulkTagRemovalCommandValidatorTests
{
    private static readonly Guid User = Guid.NewGuid();

    [Fact]
    public void Delete_And_Restore_RefuseAnEmptyListAndMoreThan100Items()
    {
        var ids = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToList();

        new BulkDeleteTagsCommandValidator().TestValidate(new BulkDeleteTagsCommand(User, []))
            .ShouldHaveValidationErrorFor(c => c.TagIds).WithErrorCode(ValidationErrorCodes.BulkItemsRequired);
        new BulkDeleteTagsCommandValidator().TestValidate(new BulkDeleteTagsCommand(User, ids))
            .ShouldHaveValidationErrorFor(c => c.TagIds).WithErrorCode(ValidationErrorCodes.BulkTagItemsLimit);
        new BulkRestoreTagsCommandValidator().TestValidate(new BulkRestoreTagsCommand(User, ids))
            .ShouldHaveValidationErrorFor(c => c.TagIds).WithErrorCode(ValidationErrorCodes.BulkTagItemsLimit);
        new BulkRestoreTagsCommandValidator().TestValidate(new BulkRestoreTagsCommand(User, ids.Take(100).ToList()))
            .ShouldNotHaveAnyValidationErrors();
    }
}
