using MediatR;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Notifications.Commands;

public record BulkDeleteNotificationsCommand(
    Guid UserId,
    IReadOnlyList<Guid> NotificationIds) : IRequest<Result<BulkNotificationResult>>, IBulkNotificationCommand;

public class BulkDeleteNotificationsCommandHandler(
    IGenericRepository<Notification> notificationRepository,
    IUnitOfWork unitOfWork) : IRequestHandler<BulkDeleteNotificationsCommand, Result<BulkNotificationResult>>
{
    public async Task<Result<BulkNotificationResult>> Handle(
        BulkDeleteNotificationsCommand request, CancellationToken cancellationToken) =>
        Result.Success(await BulkNotificationApplier.ApplyAsync(
            request, notificationRepository, unitOfWork, n => n.SoftDelete(), cancellationToken));
}
