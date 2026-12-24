using MediatR;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Notifications.Commands;

public record TestPushNotificationResponse(int SubscriptionCount, string Status, string? Error = null);

public record TestPushNotificationCommand(Guid UserId) : IRequest<Result<TestPushNotificationResponse>>;

public class TestPushNotificationCommandHandler(
    IGenericRepository<PushSubscription> pushSubscriptionRepository,
    IPushNotificationService pushService,
    IGenericRepository<User> userRepository) : IRequestHandler<TestPushNotificationCommand, Result<TestPushNotificationResponse>>
{
    public async Task<Result<TestPushNotificationResponse>> Handle(TestPushNotificationCommand request, CancellationToken cancellationToken)
    {
        var subscriptionCount = await pushSubscriptionRepository.CountAsync(
            s => s.UserId == request.UserId,
            cancellationToken);

        if (subscriptionCount == 0)
            return Result.Failure<TestPushNotificationResponse>(ErrorMessages.NoPushSubscriptions);

        try
        {
            var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
            var (title, body) = LocaleHelper.IsPortuguese(user?.Language)
                ? ("Teste do Orbit", "As notificações push estão funcionando.")
                : ("Orbit test", "Push notifications are working.");
            var accepted = await pushService.TrySendToUserAsync(
                request.UserId, title, body, NotificationUrls.Home, cancellationToken);
            return Result.Success(accepted ? new TestPushNotificationResponse(subscriptionCount, "sent") : Failed(subscriptionCount));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result.Success(Failed(subscriptionCount));
        }
    }

    private static TestPushNotificationResponse Failed(int subscriptionCount) =>
        new(subscriptionCount, "failed", "Failed to send push notification");
}
