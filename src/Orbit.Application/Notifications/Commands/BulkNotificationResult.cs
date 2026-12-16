using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Notifications.Commands;

/// <summary>A bulk notification command: one list of notification ids that belong to one account.</summary>
public interface IBulkNotificationCommand
{
    Guid UserId { get; }
    IReadOnlyList<Guid> NotificationIds { get; }
}

public record BulkNotificationItemResult(
    int Index,
    BulkItemStatus Status,
    Guid NotificationId,
    string? Error = null);

public record BulkNotificationResult(IReadOnlyList<BulkNotificationItemResult> Results);

/// <summary>
/// Applies one change to every notification of a bulk call with one query and one save.
/// An id that is unknown, soft-deleted or owned by another account is a failed item, never a write.
/// </summary>
internal static class BulkNotificationApplier
{
    public const string NotFoundError = "Notification not found or not owned by user.";
    public const string DuplicateError = "Notification id is listed more than once.";

    public static async Task<BulkNotificationResult> ApplyAsync(
        IBulkNotificationCommand command,
        IGenericRepository<Notification> notificationRepository,
        IUnitOfWork unitOfWork,
        Action<Notification> apply,
        CancellationToken cancellationToken)
    {
        var requested = command.NotificationIds.Distinct().ToList();
        var userId = command.UserId;
        var owned = (await notificationRepository.FindTrackedAsync(
                n => requested.Contains(n.Id) && n.UserId == userId, cancellationToken))
            .ToDictionary(n => n.Id);
        var seen = new HashSet<Guid>();
        var results = new List<BulkNotificationItemResult>(command.NotificationIds.Count);

        for (var index = 0; index < command.NotificationIds.Count; index++)
        {
            var id = command.NotificationIds[index];
            if (!seen.Add(id))
                results.Add(new BulkNotificationItemResult(index, BulkItemStatus.Failed, id, DuplicateError));
            else if (!owned.TryGetValue(id, out var notification))
                results.Add(new BulkNotificationItemResult(index, BulkItemStatus.Failed, id, NotFoundError));
            else
            {
                apply(notification);
                results.Add(new BulkNotificationItemResult(index, BulkItemStatus.Success, id));
            }
        }

        if (results.Any(r => r.Status == BulkItemStatus.Success))
            await unitOfWork.SaveChangesAsync(cancellationToken);
        return new BulkNotificationResult(results);
    }
}
