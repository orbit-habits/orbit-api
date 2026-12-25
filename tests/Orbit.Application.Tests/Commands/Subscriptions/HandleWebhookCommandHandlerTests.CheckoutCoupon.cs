using System.Linq.Expressions;
using System.Text;
using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Entities;
using Stripe.Checkout;

namespace Orbit.Application.Tests.Commands.Subscriptions;

public partial class HandleWebhookCommandHandlerTests
{
    [Theory]
    [InlineData("none", "coupon_ready", "coupon_waiting")]
    [InlineData("coupon_ready", "coupon_waiting", null)]
    [InlineData("coupon_waiting", "coupon_ready", null)]
    [InlineData("coupon_gone", "coupon_ready", "coupon_waiting")]
    [InlineData(null, "coupon_waiting", null)]
    public async Task Handle_PaidCheckout_RemovesOnlyTheCouponThatItUsed(string? checkoutCoupon, string ready, string? waiting)
    {
        var user = User.Create("Alex", "coupons@example.com").Value;
        user.AddReferralCoupon("coupon_ready");
        user.AddReferralCoupon("coupon_waiting");
        _userRepo.FindOneTrackedIgnoringFiltersAsync(Arg.Any<Expression<Func<User, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(user);
        StubSubscription("sub_paid", FirstPaidAtUtc);
        var metadata = new Dictionary<string, string> { ["userId"] = UserId.ToString() };
        if (checkoutCoupon is not null)
            metadata["referralCouponId"] = checkoutCoupon;
        var (json, signature) = BuildSignedEvent("checkout.session.completed", System.Text.Json.JsonSerializer.Serialize(new Session
        {
            Id = "cs_coupon",
            Object = "checkout.session",
            PaymentStatus = "paid",
            CustomerId = "cus_test",
            SubscriptionId = "sub_paid",
            Metadata = metadata
        }));

        var result = await _handler.Handle(new(Encoding.UTF8.GetBytes(json), signature), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        user.HasActivePaidSubscription.Should().BeTrue();
        user.ReferralCouponId.Should().Be(ready);
        user.WaitingReferralCouponIds.Should().Be(waiting);
    }
}
