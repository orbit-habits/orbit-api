using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Services;

/// <summary>
/// Sends the push of a notice that was recorded during the quiet hours. A notice that the person
/// already read or deleted sends nothing.
/// </summary>
public sealed class DeferredNotificationPushJob(OrbitDbContext dbContext, IPushNotificationService pushService)
{
    public async Task ExecuteAsync(Guid notificationId, CancellationToken cancellationToken)
    {
        var notification = await dbContext.Notifications.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == notificationId && !row.IsRead, cancellationToken);
        if (notification is null)
            return;

        await pushService.SendToUserAsync(
            notification.UserId, notification.Title, notification.Body, notification.Url, cancellationToken);
    }
}
