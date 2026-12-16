using Orbit.Application.Tags.Commands;

namespace Orbit.Application.Tags.Validators;

public class BulkDeleteTagsCommandValidator()
    : BulkTagCommandValidatorBase<BulkDeleteTagsCommand, Guid>(c => c.UserId, c => c.TagIds);

public class BulkRestoreTagsCommandValidator()
    : BulkTagCommandValidatorBase<BulkRestoreTagsCommand, Guid>(c => c.UserId, c => c.TagIds);
