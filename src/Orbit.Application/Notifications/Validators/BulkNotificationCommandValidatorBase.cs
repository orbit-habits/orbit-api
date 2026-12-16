using FluentValidation;
using Orbit.Application.Common;
using Orbit.Application.Notifications.Commands;

namespace Orbit.Application.Notifications.Validators;

/// <summary>
/// Shared rules of the bulk notification commands: a non-empty list of at most
/// <see cref="AppConstants.MaxBulkOperationSize"/> ids, refused whole before any write.
/// </summary>
public abstract class BulkNotificationCommandValidatorBase<TCommand> : AbstractValidator<TCommand>
    where TCommand : IBulkNotificationCommand
{
    protected BulkNotificationCommandValidatorBase()
    {
        RuleFor(x => x.UserId).NotEmpty();

        RuleFor(x => x.NotificationIds)
            .NotEmpty()
            .WithCopy(ValidationErrorCodes.BulkNotificationIdsRequired)
            .Must(ids => ids is null || ids.Count <= AppConstants.MaxBulkOperationSize)
            .WithCopy(ValidationErrorCodes.BulkNotificationLimit);

        RuleForEach(x => x.NotificationIds).NotEmpty();
    }
}

public class BulkMarkNotificationsReadCommandValidator
    : BulkNotificationCommandValidatorBase<BulkMarkNotificationsReadCommand>;

public class BulkDeleteNotificationsCommandValidator
    : BulkNotificationCommandValidatorBase<BulkDeleteNotificationsCommand>;
