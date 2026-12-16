using MediatR;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Notifications.Commands;

public record BulkMarkNotificationsReadCommand(
    Guid UserId,
    IReadOnlyList<Guid> NotificationIds) : IRequest<Result<BulkNotificationResult>>, IBulkNotificationCommand;

public class BulkMarkNotificationsReadCommandHandler(
    IGenericRepository<Notification> notificationRepository,
    IUnitOfWork unitOfWork) : IRequestHandler<BulkMarkNotificationsReadCommand, Result<BulkNotificationResult>>
{
    public async Task<Result<BulkNotificationResult>> Handle(
        BulkMarkNotificationsReadCommand request, CancellationToken cancellationToken) =>
        Result.Success(await BulkNotificationApplier.ApplyAsync(
            request, notificationRepository, unitOfWork, n => n.MarkAsRead(), cancellationToken));
}
