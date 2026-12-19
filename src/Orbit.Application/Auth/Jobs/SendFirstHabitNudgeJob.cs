using Hangfire;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Notifications;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Auth.Jobs;

/// <summary>
/// Sends one message to an account that still has no habit a day after signup.
/// The send time is saved before the push leaves, so a retry can lose the message but never repeat it.
/// </summary>
public sealed class SendFirstHabitNudgeJob(
    IGenericRepository<User> userRepository,
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<PushSubscription> subscriptionRepository,
    IGenericRepository<Notification> notificationRepository,
    IPushNotificationService pushService,
    IBackgroundJobClient backgroundJobClient,
    IProductAnalytics productAnalytics,
    TimeProvider clock,
    ILogger<SendFirstHabitNudgeJob> logger,
    IUnitOfWork unitOfWork)
{
    public static readonly TimeSpan DelayAfterSignup = TimeSpan.FromHours(24);

    private const int DeferredSendHour = 9;
    private const string Title = "Orbit";
    private const string EnglishBody = "What is one thing you want to keep up? Tell Orbit and it sets the days.";
    private const string PortugueseBody = "Que hábito você quer manter? Conte para o Orbit e ele organiza os dias.";

    public async Task ExecuteAsync(Guid userId)
    {
        DateTimeOffset? deferredUntil = null;
        Delivery? delivery = null;

        await SignupWork.RunAsync(userId, userRepository, unitOfWork, async user =>
        {
            (deferredUntil, delivery) = (null, null);
            if (user.IsDeactivated || !user.ProactiveAiEnabled || user.FirstHabitNudgeSentAtUtc is not null)
                return;

            var now = clock.GetUtcNow();
            var timeZone = TimeZoneHelper.FindTimeZone(user.TimeZone, logger, user.Id);
            var localNow = TimeZoneInfo.ConvertTime(now, timeZone);
            if (ProactiveRules.IsQuiet(localNow.Hour))
            {
                deferredUntil = NextSendTime(localNow.DateTime, timeZone);
                return;
            }

            if (await habitRepository.AnyIgnoringFiltersAsync(habit => habit.UserId == userId))
                return;

            var devices = await subscriptionRepository.FindAsync(device => device.UserId == userId);
            if (devices.Count == 0)
                return;

            var body = LocaleHelper.IsPortuguese(user.Language) ? PortugueseBody : EnglishBody;
            user.MarkFirstHabitNudgeSent(now.UtcDateTime);
            await notificationRepository.AddAsync(Notification.Create(userId, Title, body, NotificationUrls.Home));
            delivery = new Delivery(body, user.Plan.ToString(),
                string.Join(',', devices.Select(PlatformOf).Distinct().Order(StringComparer.Ordinal)));
        });

        if (deferredUntil is { } sendAt)
            backgroundJobClient.Schedule<SendFirstHabitNudgeJob>(job => job.ExecuteAsync(userId), sendAt);

        if (delivery is null)
            return;

        await pushService.SendToUserAsync(userId, Title, delivery.Body, NotificationUrls.Home);
        AnalyticsCapture.SafeCaptureUserEvent(productAnalytics, logger, userId, delivery.Plan,
            "first_habit_nudge_sent", new Dictionary<string, object> { ["platform"] = delivery.Platform });
    }

    private static DateTimeOffset NextSendTime(DateTime localNow, TimeZoneInfo timeZone)
    {
        var day = localNow.Hour < DeferredSendHour ? localNow.Date : localNow.Date.AddDays(1);
        var local = DateTime.SpecifyKind(day.AddHours(DeferredSendHour), DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, timeZone), TimeSpan.Zero);
    }

    private static string PlatformOf(PushSubscription device) => device.Transport switch
    {
        PushTransport.Fcm => "android",
        PushTransport.Apns => device.ApnsTopic is null ? "ios" : "macos",
        PushTransport.Wns => "windows",
        _ => "web"
    };

    private sealed record Delivery(string Body, string Plan, string Platform);
}
