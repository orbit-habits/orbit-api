using System.Linq.Expressions;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Entities;
using Stripe;

namespace Orbit.Application.Tests.Commands.Subscriptions;

public partial class HandleWebhookCommandHandlerTests
{
    private static readonly DateTime FirstPaidAtUtc = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Handle_SecondPaidCheckout_KeepsTheNewestAndCancelsTheOlderWithCredit()
    {
        var user = HoldSubscription("sub_first", FirstPaidAtUtc);
        StubSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));

        var result = await PayCheckoutAsync("sub_second");

        result.IsSuccess.Should().BeTrue();
        user.StripeSubscriptionId.Should().Be("sub_second");
        user.HasActivePaidSubscription.Should().BeTrue();
        await ReceivedCancelAsync("sub_first", withCredit: true);
        await DidNotCancelAsync("sub_second");
    }

    [Fact]
    public async Task Handle_MessageOfTheOlderCheckoutComesLast_KeepsTheNewest()
    {
        var user = HoldSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));
        StubSubscription("sub_first", FirstPaidAtUtc);

        await PayCheckoutAsync("sub_first");

        user.StripeSubscriptionId.Should().Be("sub_second");
        user.HasActivePaidSubscription.Should().BeTrue();
        await ReceivedCancelAsync("sub_first", withCredit: true);
        await DidNotCancelAsync("sub_second");
    }

    [Fact]
    public async Task Handle_LaterMessageOfTheFirstCameBefore_StillKeepsTheNewest()
    {
        var user = HoldSubscription("sub_first", FirstPaidAtUtc);
        user.SetStripeSubscription("sub_first", DateTime.UtcNow.AddMonths(1), eventCreatedAtUtc: DateTime.UtcNow.AddMinutes(1));
        StubSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));

        await PayCheckoutAsync("sub_second");

        user.StripeSubscriptionId.Should().Be("sub_second");
        await ReceivedCancelAsync("sub_first", withCredit: true);
    }

    [Fact]
    public async Task Handle_OlderSubscriptionWithUnpaidInvoice_IsCanceledWithNoCredit()
    {
        HoldSubscription("sub_first", FirstPaidAtUtc, "past_due");
        StubSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));

        await PayCheckoutAsync("sub_second");

        await ReceivedCancelAsync("sub_first", withCredit: false);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("incomplete_expired")]
    [InlineData(null)]
    public async Task Handle_HeldSubscriptionAlreadyEnded_CancelsNothing(string? heldStatus)
    {
        var user = HoldSubscription("sub_first", FirstPaidAtUtc, heldStatus ?? "active");
        if (heldStatus is null)
            _subscriptionService.GetAsync("sub_first", Arg.Any<SubscriptionGetOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new StripeException(HttpStatusCode.NotFound, new StripeError { Code = "resource_missing" }, "missing"));
        StubSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));

        var result = await PayCheckoutAsync("sub_second");

        result.IsSuccess.Should().BeTrue();
        user.StripeSubscriptionId.Should().Be("sub_second");
        await DidNotCancelAsync("sub_first");
    }

    [Fact]
    public async Task Handle_CancelOfTheOlderFails_FailsWithAnErrorLogSoStripeSendsItAgain()
    {
        HoldSubscription("sub_first", FirstPaidAtUtc);
        StubSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));
        _subscriptionService.CancelAsync("sub_first", Arg.Any<SubscriptionCancelOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new StripeException(HttpStatusCode.ServiceUnavailable, new StripeError(), "unavailable"));

        var result = await PayCheckoutAsync("sub_second");

        result.IsFailure.Should().BeTrue();
        _logger.ReceivedCalls().Should().Contain(call => call.GetMethodInfo().Name == nameof(ILogger.Log)
            && Equals(call.GetArguments()[0], LogLevel.Error));
        _analytics.DidNotReceive().CaptureUserEvent(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    /// <summary>
    /// The cancel of the older plan reached Stripe, and the transaction of the paid message rolled back. The deletion message
    /// of the older plan is then saved first, with a later time than the paid message that Stripe sends again.
    /// </summary>
    [Fact]
    public async Task Handle_PaidMessageSentAgainAfterTheOlderPlanWasDeleted_GivesPro()
    {
        var user = HoldSubscription("sub_first", FirstPaidAtUtc, "canceled");
        StubSubscription("sub_second", FirstPaidAtUtc.AddMinutes(5));
        var paidAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        await SendAsync("customer.subscription.deleted", BuildSubscriptionJson("sub_first", "canceled"), paidAt.AddSeconds(20));
        user.HasActivePaidSubscription.Should().BeFalse();
        var result = await PayCheckoutAsync("sub_second", paidAt);

        result.IsSuccess.Should().BeTrue();
        user.StripeSubscriptionId.Should().Be("sub_second");
        user.HasActivePaidSubscription.Should().BeTrue();
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("incomplete_expired")]
    [InlineData("unpaid")]
    public async Task Handle_PaidMessageOfAPlanThatAlreadyEnded_GivesNoProAndUsesItsCoupon(string paidStatus)
    {
        var user = User.Create("Alex", "ended-plan@example.com").Value;
        user.SetReferralCoupon("coupon_used");
        _userRepo.FindOneTrackedIgnoringFiltersAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(user);
        StubSubscription("sub_ended", FirstPaidAtUtc, paidStatus);

        var result = await PayCheckoutAsync("sub_ended");

        result.IsSuccess.Should().BeTrue();
        user.HasActivePaidSubscription.Should().BeFalse();
        user.StripeSubscriptionId.Should().BeNull();
        user.ReferralCouponId.Should().BeNull("Stripe accepts each coupon one time, so a used one would block the next checkout");
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        _analytics.DidNotReceive().CaptureUserEvent(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("incomplete_expired")]
    [InlineData("unpaid")]
    public async Task Handle_PaidMessageOfAPlanThatAlreadyEnded_KeepsTheLivePlan(string paidStatus)
    {
        var user = HoldSubscription("sub_live", FirstPaidAtUtc);
        StubSubscription("sub_ended", FirstPaidAtUtc.AddMinutes(5), paidStatus);

        await PayCheckoutAsync("sub_ended");

        user.StripeSubscriptionId.Should().Be("sub_live");
        user.HasActivePaidSubscription.Should().BeTrue();
        await DidNotCancelAsync("sub_live");
    }

    /// <summary>The first card was refused and the second one paid. Stripe does not promise the order of its messages.</summary>
    [Fact]
    public async Task Handle_RefusedPaymentFromBeforeTheCheckoutComesLast_ShowsNoPaymentProblem()
    {
        var user = User.Create("Alex", "second-card@example.com").Value;
        _userRepo.FindOneTrackedIgnoringFiltersAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(user);
        StubSubscription("sub_paid", FirstPaidAtUtc);
        var paidAt = DateTimeOffset.UtcNow.AddMinutes(-1);

        await PayCheckoutAsync("sub_paid", paidAt);
        await SendAsync("invoice.payment_failed", BuildInvoiceJson("sub_paid"), paidAt.AddSeconds(-30));

        user.HasActivePaidSubscription.Should().BeTrue();
        user.SubscriptionLapseReason.Should().BeNull();
    }

    private User HoldSubscription(string id, DateTime createdAtUtc, string status = "active")
    {
        var user = User.Create("Alex", "two-checkouts@example.com").Value;
        user.SetStripeCustomerId("cus_test");
        user.SetStripeSubscription(id, DateTime.UtcNow.AddMonths(1));
        StubSubscription(id, createdAtUtc, status);
        _unitOfWork.PassThroughTransactions();
        _userRepo.FindOneTrackedIgnoringFiltersAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(user);
        return user;
    }

    private void StubSubscription(string id, DateTime createdAtUtc, string status = "active")
    {
        var subscription = CreateMockSubscription(id);
        subscription.Created = createdAtUtc;
        subscription.Status = status;
        _subscriptionService.GetAsync(id, Arg.Any<SubscriptionGetOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(subscription);
    }

    private Task<Orbit.Domain.Common.Result> PayCheckoutAsync(string subscriptionId, DateTimeOffset? createdAt = null) =>
        SendAsync("checkout.session.completed", BuildCheckoutSessionJson(UserId.ToString(), subscriptionId, "cus_test"), createdAt);

    private Task<Orbit.Domain.Common.Result> SendAsync(string eventType, string dataObjectJson, DateTimeOffset? createdAt)
    {
        var (json, signature) = BuildSignedEvent(eventType, dataObjectJson, createdAt);
        return _handler.Handle(new(Encoding.UTF8.GetBytes(json), signature), CancellationToken.None);
    }

    private Task ReceivedCancelAsync(string id, bool withCredit) => _subscriptionService.Received(1).CancelAsync(id,
        Arg.Is<SubscriptionCancelOptions>(options => options.Prorate == withCredit && options.InvoiceNow == withCredit),
        Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>());

    private Task DidNotCancelAsync(string id) => _subscriptionService.DidNotReceive().CancelAsync(id,
        Arg.Any<SubscriptionCancelOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>());
}
