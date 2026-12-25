using MediatR;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orbit.Application.Behaviors;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Stripe;
using Stripe.Checkout;

namespace Orbit.Application.Subscriptions.Commands;

public record HandleWebhookCommand(ReadOnlyMemory<byte> Body, string Signature) : IRequest<Result>, IConcurrencyRetryable;

public partial class HandleWebhookCommandHandler(
    IGenericRepository<User> userRepository,
    IUnitOfWork unitOfWork,
    IOptions<StripeSettings> stripeSettings,
    SubscriptionService subscriptionService,
    IGenericRepository<ProcessedStripeEvent> processedEventRepository,
    IProductAnalytics productAnalytics,
    ILogger<HandleWebhookCommandHandler> logger) : IRequestHandler<HandleWebhookCommand, Result>
{
    /// <summary>
    /// The Stripe account also sells products that are not Orbit, and each endpoint receives the events of all of them.
    /// Orbit opens only subscription checkouts, and the other products open only payment checkouts.
    /// </summary>
    private const string OtherProductCheckoutMode = "payment";

    private static readonly TimeSpan ProviderDeadline = TimeSpan.FromSeconds(10);

    private readonly StripeSettings _settings = stripeSettings.Value;

    public async Task<Result> Handle(HandleWebhookCommand request, CancellationToken cancellationToken)
    {
        LogStripeWebhookReceived(logger, request.Body.Length);

        if (string.IsNullOrEmpty(_settings.WebhookSecret))
        {
            LogWebhookSecretNotConfigured(logger);
            return Result.Failure(ErrorMessages.WebhookSecretNotConfigured);
        }

        Event stripeEvent;
        try
        {
            StripeWebhookSignature.Verify(request.Body.Span, request.Signature, _settings.WebhookSecret);
            stripeEvent = EventUtility.ParseEvent(Encoding.UTF8.GetString(request.Body.Span), throwOnApiVersionMismatch: true);
        }
        catch (StripeException ex)
        {
            LogWebhookSignatureVerificationFailed(logger, ex);
            return Result.Failure(ErrorMessages.InvalidWebhookSignature);
        }
        catch (System.Text.Json.JsonException ex)
        {
            LogWebhookSignatureVerificationFailed(logger, ex);
            return Result.Failure(ErrorMessages.InvalidWebhookSignature);
        }

        LogStripeEventType(logger, stripeEvent.Type, stripeEvent.Id);

        if (await processedEventRepository.AnyAsync(e => e.EventId == stripeEvent.Id, cancellationToken))
        {
            LogDuplicateEvent(logger, stripeEvent.Id);
            return Result.Success();
        }

        await processedEventRepository.AddAsync(ProcessedStripeEvent.Create(stripeEvent.Id), cancellationToken);

        try
        {
            var saved = false;
            switch (stripeEvent.Type)
            {
                case "checkout.session.completed":
                case "checkout.session.async_payment_succeeded":
                    saved = await HandleCheckoutSession(stripeEvent, cancellationToken);
                    break;

                case "invoice.paid":
                    saved = await HandleInvoicePaid(stripeEvent, cancellationToken);
                    break;

                case "invoice.payment_failed":
                    saved = await HandleInvoicePaymentFailed(stripeEvent, cancellationToken);
                    break;

                case "customer.subscription.deleted":
                    saved = await HandleSubscriptionDeleted(stripeEvent, cancellationToken);
                    break;

                case "customer.subscription.updated":
                    saved = await HandleSubscriptionUpdated(stripeEvent, cancellationToken);
                    break;
            }
            if (!saved) await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (DbUniqueViolation.IsUniqueViolation(ex))
        {
            LogDuplicateEvent(logger, stripeEvent.Id);
            return Result.Success();
        }
        catch (StripeException ex)
        {
            LogErrorProcessingStripeEvent(logger, ex, stripeEvent.Type);
            return Result.Failure(ErrorMessages.WebhookStripeApiError);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DbUpdateConcurrencyException)
        {
            LogErrorProcessingStripeEvent(logger, ex, stripeEvent.Type);
            return Result.Failure(ErrorMessages.WebhookProcessingFailed);
        }

        return Result.Success();
    }

    private async Task<Subscription> FetchSubscriptionAsync(string id, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProviderDeadline);
        return await subscriptionService.GetAsync(id, cancellationToken: deadline.Token);
    }

    private async Task<bool> HandleCheckoutSession(Event stripeEvent, CancellationToken ct)
    {
        var session = stripeEvent.Data.Object as Session;
        LogCheckoutSession(logger, session?.Id, session?.SubscriptionId ?? session?.Subscription?.Id,
            session?.Metadata != null ? string.Join(",", session.Metadata.Keys) : "null");

        if (session?.Mode == OtherProductCheckoutMode)
            return false;

        var subscriptionId = session?.SubscriptionId ?? session?.Subscription?.Id;

        if (session?.Metadata?.TryGetValue(CheckoutMetadata.UserId, out var userIdStr) != true
            || !Guid.TryParse(userIdStr, out var uid))
        {
            LogCheckoutUserIdExtractionFailed(logger);
            throw new InvalidOperationException(
                $"{stripeEvent.Type} missing or invalid userId metadata (session: {session?.Id ?? "null"}).");
        }

        if (session.PaymentStatus != "paid")
        {
            LogCheckoutAwaitingPayment(logger, session.Id, session.PaymentStatus);
            return false;
        }

        var user = await userRepository.FindOneTrackedIgnoringFiltersAsync(u => u.Id == uid, ct);
        LogUserFound(logger, user is not null, subscriptionId);

        if (user is null || subscriptionId is null)
            return false;

        return await GrantCheckoutSubscriptionAsync(user, session, subscriptionId, stripeEvent.Created, ct);
    }

    private async Task<bool> GrantCheckoutSubscriptionAsync(
        User user, Session session, string subscriptionId, DateTime eventCreatedAtUtc, CancellationToken ct)
    {
        var customerId = session.CustomerId ?? session.Customer?.Id;
        if (!CanLinkCheckoutCustomer(user, customerId))
            return false;

        var subscription = await ReadCheckoutSubscriptionAsync(session, subscriptionId, ct);
        var interval = GetSubscriptionInterval(subscription);
        var periodEnd = GetPeriodEnd(subscription, interval);

        var isNewSubscription = user.StripeSubscriptionId != subscriptionId;
        if (isNewSubscription && HasEnded(subscription))
        {
            UseCheckoutCoupon(user, session, isNewSubscription);
            LogCheckoutOfEndedSubscription(logger, user.Id, subscriptionId, subscription.Status);
            return false;
        }

        if (await FindOtherLiveSubscriptionAsync(user, subscription, ct) is { } other)
            return await KeepNewestSubscriptionAsync(user, session, subscription, other, ct);

        user.SetStripeCustomerId(customerId ?? "");
        user.SetStripeSubscription(subscriptionId, periodEnd, interval,
            isNewSubscription ? TimeForNewSubscription(user, eventCreatedAtUtc) : eventCreatedAtUtc);

        UseCheckoutCoupon(user, session, isNewSubscription);

        await unitOfWork.SaveChangesAsync(ct);
        LogUserUpgradedToPro(logger, user.Id, periodEnd);
        AnalyticsCapture.SafeCaptureUserEvent(productAnalytics, logger, user, "subscription_started");
        return true;
    }

    /// <summary>
    /// The stored time can come from the end of the subscription held before, and it must not refuse the one just paid, whose
    /// state was read from Stripe a moment ago. A later time still counts, so an older message of the new subscription stays
    /// refused. Stripe promises no order: https://docs.stripe.com/webhooks#event-ordering
    /// </summary>
    private static DateTime? TimeForNewSubscription(User user, DateTime eventCreatedAtUtc) =>
        eventCreatedAtUtc < user.StripeSubscriptionEventCreatedAtUtc ? null : eventCreatedAtUtc;

    /// <summary>
    /// Removes only the coupon that the checkout names, so a coupon earned while the page was open stays. A checkout from
    /// before that field removes the ready coupon, as it did then.
    /// </summary>
    private void UseCheckoutCoupon(User user, Session session, bool isNewSubscription)
    {
        var usedCouponId = session.Metadata?.GetValueOrDefault(CheckoutMetadata.ReferralCoupon) switch
        {
            null => isNewSubscription && !string.IsNullOrEmpty(user.ReferralCouponId) ? user.UseReferralCoupon() : null,
            CheckoutMetadata.NoReferralCoupon => null,
            var couponId => user.UseReferralCoupon(couponId) ? couponId : null
        };
        if (usedCouponId is not null)
            LogClearingReferralCoupon(logger, usedCouponId, user.Id);
    }

    /// <summary>The subscription that the account already holds, when Stripe can still renew it beside the one just paid.</summary>
    private async Task<Subscription?> FindOtherLiveSubscriptionAsync(User user, Subscription paid, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(user.StripeSubscriptionId) || user.StripeSubscriptionId == paid.Id)
            return null;
        try
        {
            var held = await FetchSubscriptionAsync(user.StripeSubscriptionId, ct);
            return IsLive(held) ? held : null;
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Two paid checkouts must not leave two subscriptions that renew. The account row is written before the cancel, in one
    /// transaction, so the message of the canceled subscription waits and then finds no account to downgrade. A cancel that
    /// fails rolls the event back, and Stripe sends it again: https://docs.stripe.com/webhooks#retries
    /// </summary>
    private async Task<bool> KeepNewestSubscriptionAsync(
        User user, Session session, Subscription paid, Subscription held, CancellationToken ct)
    {
        var (newest, older) = paid.Created >= held.Created ? (paid, held) : (held, paid);
        var interval = GetSubscriptionInterval(newest);
        await unitOfWork.ExecuteOnceInTransactionAsync(async token =>
        {
            user.SetStripeCustomerId(session.CustomerId ?? session.Customer?.Id ?? "");
            user.SetStripeSubscription(newest.Id, GetPeriodEnd(newest, interval), interval);
            UseCheckoutCoupon(user, session, isNewSubscription: true);
            await unitOfWork.SaveChangesAsync(token);
            await CancelWithCreditAsync(older, token);
        }, ct);
        LogSecondSubscriptionCanceled(logger, user.Id, older.Id, newest.Id);
        if (newest == paid)
            AnalyticsCapture.SafeCaptureUserEvent(productAnalytics, logger, user, "subscription_started");
        return true;
    }

    /// <summary>
    /// The final invoice turns the unused time into a credit for the next invoice of the customer. A subscription whose
    /// invoice is not paid gets no credit, because Stripe would credit time that nobody paid:
    /// https://docs.stripe.com/billing/subscriptions/prorations
    /// </summary>
    private async Task CancelWithCreditAsync(Subscription subscription, CancellationToken ct)
    {
        var isPaid = subscription.Status == "active";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProviderDeadline);
        try
        {
            await subscriptionService.CancelAsync(subscription.Id,
                new SubscriptionCancelOptions { Prorate = isPaid, InvoiceNow = isPaid }, cancellationToken: deadline.Token);
        }
        catch (StripeException ex) when (IsMissing(ex))
        {
            LogSecondSubscriptionAlreadyGone(logger, subscription.Id);
        }
    }

    /// <summary>
    /// The statuses that give no access. An unpaid subscription still exists, but Stripe asks to revoke its access:
    /// https://docs.stripe.com/billing/subscriptions/overview#subscription-statuses
    /// </summary>
    private static bool HasEnded(Subscription subscription) => !IsLive(subscription) || subscription.Status == "unpaid";

    private static bool IsLive(Subscription subscription) => subscription.Status is not ("canceled" or "incomplete_expired");

    private static bool IsMissing(StripeException exception) =>
        exception.HttpStatusCode == System.Net.HttpStatusCode.NotFound || exception.StripeError?.Code == "resource_missing";

    private static bool CanLinkCheckoutCustomer(User user, string? customerId) =>
        user.StripeCustomerGeneration == 0
        || !string.IsNullOrWhiteSpace(customerId) && user.StripeCustomerId == customerId;

    private Task<Subscription> ReadCheckoutSubscriptionAsync(Session session, string subscriptionId, CancellationToken ct) =>
        session.Subscription is { Items.Data.Count: > 0 } expanded
            ? Task.FromResult(expanded)
            : FetchSubscriptionAsync(subscriptionId, ct);

    private async Task<bool> HandleInvoicePaid(Event stripeEvent, CancellationToken ct)
    {
        var invoice = stripeEvent.Data.Object as Invoice;
        var invoiceSubId = invoice?.Parent?.SubscriptionDetails?.SubscriptionId;
        LogInvoicePaid(logger, invoiceSubId);

        if (invoiceSubId is null)
            return false;

        var user = await userRepository.FindOneTrackedIgnoringFiltersAsync(
            u => u.StripeSubscriptionId == invoiceSubId, ct);

        if (user is null)
            return false;

        var (periodEnd, interval) = await ReadInvoicePeriodAsync(invoice!, invoiceSubId, ct);
        user.SetStripeSubscription(invoiceSubId, periodEnd, interval, stripeEvent.Created);
        await unitOfWork.SaveChangesAsync(ct);
        LogSubscriptionRenewed(logger, user.Id, periodEnd);
        AnalyticsCapture.SafeCaptureUserEvent(productAnalytics, logger, user, "subscription_renewed");
        return true;
    }

    private async Task<(DateTime PeriodEnd, SubscriptionInterval Interval)> ReadInvoicePeriodAsync(Invoice invoice, string subscriptionId, CancellationToken ct)
    {
        if (invoice.Parent?.SubscriptionDetails?.Subscription is { Items.Data.Count: > 0 } expanded)
        {
            var expandedInterval = GetSubscriptionInterval(expanded);
            return (GetPeriodEnd(expanded, expandedInterval), expandedInterval);
        }
        if (invoice.Lines?.Data is [var line]
            && line.Parent?.SubscriptionItemDetails is { Proration: false } parent && parent.Subscription == subscriptionId
            && line.Pricing?.PriceDetails?.Price?.Recurring is { Interval: "year" or "month" } recurring
            && line.Period is { End: var endAtUtc } && endAtUtc > DateTime.UnixEpoch)
            return (endAtUtc, recurring.Interval == "year" ? SubscriptionInterval.Yearly : SubscriptionInterval.Monthly);
        var subscription = await FetchSubscriptionAsync(subscriptionId, ct);
        var interval = GetSubscriptionInterval(subscription);
        return (GetPeriodEnd(subscription, interval), interval);
    }

    private async Task<bool> HandleSubscriptionDeleted(Event stripeEvent, CancellationToken ct)
    {
        var subscription = stripeEvent.Data.Object as Subscription;
        LogSubscriptionDeleted(logger, subscription?.Id);

        if (subscription is null)
            return false;

        var user = await userRepository.FindOneTrackedIgnoringFiltersAsync(
            u => u.StripeSubscriptionId == subscription.Id, ct);

        if (user is null)
            return false;

        user.CancelStripeSubscription(
            GetDeletedSubscriptionLapseReason(subscription, user), stripeEvent.Created);
        await unitOfWork.SaveChangesAsync(ct);
        LogUserDowngraded(logger, user.Id);
        AnalyticsCapture.SafeCaptureUserEvent(productAnalytics, logger, user, "subscription_canceled");
        return true;
    }

    private async Task<bool> HandleSubscriptionUpdated(Event stripeEvent, CancellationToken ct)
    {
        var subscription = stripeEvent.Data.Object as Subscription;
        LogSubscriptionUpdated(logger, subscription?.Id, subscription?.Status);

        if (subscription is null)
            return false;

        var user = await userRepository.FindOneTrackedIgnoringFiltersAsync(
            u => u.StripeSubscriptionId == subscription.Id, ct);

        if (user is null)
            return false;

        if (subscription.Status == "active")
        {
            var interval = GetSubscriptionInterval(subscription);
            var periodEnd = GetPeriodEnd(subscription, interval);
            user.SetStripeSubscription(subscription.Id, periodEnd, interval, stripeEvent.Created);
        }
        else if (subscription.Status == "canceled")
        {
            user.CancelStripeSubscription(
                GetCanceledSubscriptionLapseReason(subscription), stripeEvent.Created);
        }
        else if (subscription.Status is "unpaid" or "incomplete_expired")
        {
            user.CancelStripeSubscription(
                SubscriptionLapseReason.PaymentFailed, stripeEvent.Created);
        }

        await unitOfWork.SaveChangesAsync(ct);
        AnalyticsCapture.SafeCaptureUserEvent(productAnalytics, logger, user, "subscription_updated");
        return true;
    }

    private async Task<bool> HandleInvoicePaymentFailed(Event stripeEvent, CancellationToken ct)
    {
        var invoice = stripeEvent.Data.Object as Invoice;
        var subscriptionId = invoice?.Parent?.SubscriptionDetails?.SubscriptionId;

        if (subscriptionId is null)
            return false;

        var user = await userRepository.FindOneTrackedIgnoringFiltersAsync(
            u => u.StripeSubscriptionId == subscriptionId, ct);

        if (user is null)
            return false;

        user.RecordSubscriptionLapseReason(
            SubscriptionSource.Stripe,
            SubscriptionLapseReason.PaymentFailed,
            stripeEvent.Created);
        await unitOfWork.SaveChangesAsync(ct);
        return true;
    }

    private static SubscriptionLapseReason GetCanceledSubscriptionLapseReason(Subscription subscription) =>
        subscription.CancellationDetails?.Reason is "payment_failed" or "payment_disputed"
            ? SubscriptionLapseReason.PaymentFailed
            : SubscriptionLapseReason.Canceled;

    private static SubscriptionLapseReason GetDeletedSubscriptionLapseReason(Subscription subscription, User user) =>
        subscription.CancellationDetails?.Reason switch
        {
            "payment_failed" or "payment_disputed" => SubscriptionLapseReason.PaymentFailed,
            "cancellation_requested" => SubscriptionLapseReason.Canceled,
            _ => user.SubscriptionLapseReason ?? SubscriptionLapseReason.Expired,
        };

    private static DateTime GetPeriodEnd(Subscription subscription, SubscriptionInterval interval)
    {
        var item = subscription.Items?.Data?.FirstOrDefault();
        if (item is not null && item.CurrentPeriodEnd > DateTime.UnixEpoch)
            return item.CurrentPeriodEnd;

        var nowAtUtc = DateTime.UtcNow;
        return interval == SubscriptionInterval.Yearly
            ? nowAtUtc.AddYears(1)
            : nowAtUtc.AddMonths(1);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Stripe webhook received, body length: {Length}")]
    private static partial void LogStripeWebhookReceived(ILogger logger, int length);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Stripe event type: {Type}, id: {Id}")]
    private static partial void LogStripeEventType(ILogger logger, string type, string id);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "Error processing Stripe webhook event {Type}")]
    private static partial void LogErrorProcessingStripeEvent(ILogger logger, Exception ex, string type);

    [LoggerMessage(EventId = 4, Level = LogLevel.Information, Message = "Checkout session: id={Id}, subscription={SubId}, metadata keys={Keys}")]
    private static partial void LogCheckoutSession(ILogger logger, string? id, string? subId, string? keys);

    [LoggerMessage(EventId = 5, Level = LogLevel.Information, Message = "User found: {Found}, subscriptionId: {SubId}")]
    private static partial void LogUserFound(ILogger logger, bool found, string? subId);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Clearing referral coupon {CouponId} for user {UserId} after checkout")]
    private static partial void LogClearingReferralCoupon(ILogger logger, string? couponId, Guid userId);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "User {UserId} upgraded to Pro, expires {Expires}")]
    private static partial void LogUserUpgradedToPro(ILogger logger, Guid userId, DateTime expires);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "Invoice paid: subId={SubId}")]
    private static partial void LogInvoicePaid(ILogger logger, string? subId);

    [LoggerMessage(EventId = 9, Level = LogLevel.Information, Message = "User {UserId} subscription renewed, expires {Expires}")]
    private static partial void LogSubscriptionRenewed(ILogger logger, Guid userId, DateTime expires);

    [LoggerMessage(EventId = 10, Level = LogLevel.Information, Message = "Subscription deleted: {SubId}")]
    private static partial void LogSubscriptionDeleted(ILogger logger, string? subId);

    [LoggerMessage(EventId = 11, Level = LogLevel.Information, Message = "User {UserId} downgraded to Free")]
    private static partial void LogUserDowngraded(ILogger logger, Guid userId);

    [LoggerMessage(EventId = 12, Level = LogLevel.Information, Message = "Subscription updated: {SubId}, status={Status}")]
    private static partial void LogSubscriptionUpdated(ILogger logger, string? subId, string? status);

    [LoggerMessage(EventId = 13, Level = LogLevel.Critical, Message = "Stripe WebhookSecret is not configured -- rejecting webhook")]
    private static partial void LogWebhookSecretNotConfigured(ILogger logger);

    [LoggerMessage(EventId = 14, Level = LogLevel.Error, Message = "Stripe webhook signature verification failed")]
    private static partial void LogWebhookSignatureVerificationFailed(ILogger logger, Exception ex);

    [LoggerMessage(EventId = 15, Level = LogLevel.Warning, Message = "Could not extract userId from checkout session metadata")]
    private static partial void LogCheckoutUserIdExtractionFailed(ILogger logger);

    [LoggerMessage(EventId = 16, Level = LogLevel.Information, Message = "Discarding already-processed Stripe event {EventId}")]
    private static partial void LogDuplicateEvent(ILogger logger, string eventId);

    [LoggerMessage(EventId = 17, Level = LogLevel.Information, Message = "Checkout session {Id} grants nothing, payment status={PaymentStatus}")]
    private static partial void LogCheckoutAwaitingPayment(ILogger logger, string? id, string? paymentStatus);

    [LoggerMessage(EventId = 18, Level = LogLevel.Warning, Message = "User {UserId} paid two checkouts: canceled subscription {OlderId}, kept {NewestId}")]
    private static partial void LogSecondSubscriptionCanceled(ILogger logger, Guid userId, string olderId, string newestId);

    [LoggerMessage(EventId = 19, Level = LogLevel.Information, Message = "Second subscription {SubId} was already gone")]
    private static partial void LogSecondSubscriptionAlreadyGone(ILogger logger, string subId);

    [LoggerMessage(EventId = 20, Level = LogLevel.Warning, Message = "User {UserId} paid subscription {SubId}, which already ended with status={Status}: no Pro given")]
    private static partial void LogCheckoutOfEndedSubscription(ILogger logger, Guid userId, string subId, string status);

    private static SubscriptionInterval GetSubscriptionInterval(Subscription subscription)
    {
        var item = subscription.Items?.Data?.FirstOrDefault();
        var interval = item?.Price?.Recurring?.Interval;

        return (interval, item?.Price?.Recurring?.IntervalCount ?? 1) switch
        {
            ("year", _) => SubscriptionInterval.Yearly,
            _ => SubscriptionInterval.Monthly
        };
    }
}
