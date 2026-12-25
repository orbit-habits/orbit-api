using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services;
using Stripe;

namespace Orbit.Infrastructure.Tests.Services;

public class StripeCouponRewardServiceTests
{
    private readonly SubscriptionService _subscriptions = Substitute.For<SubscriptionService>();
    private readonly List<SubscriptionUpdateOptions> _updates = [];
    private readonly StripeCouponRewardService _service;

    public StripeCouponRewardServiceTests()
    {
        _subscriptions.UpdateAsync("sub_paid", Arg.Any<SubscriptionUpdateOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(call => { _updates.Add(call.Arg<SubscriptionUpdateOptions>()); return new Subscription(); });
        _service = new StripeCouponRewardService(Substitute.For<IGenericRepository<User>>(), _subscriptions,
            Options.Create(new StripeSettings()), NullLogger<StripeCouponRewardService>.Instance);
    }

    private void StubDiscounts(params Discount[] discounts) =>
        _subscriptions.GetAsync("sub_paid", Arg.Any<SubscriptionGetOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(new Subscription { Id = "sub_paid", Discounts = [.. discounts] });

    private static Discount DiscountOf(string id, string couponId) =>
        new() { Id = id, Source = new DiscountSource { Coupon = new Coupon { Id = couponId } } };

    [Fact]
    public async Task ApplyCoupon_SubscriptionHasADiscount_KeepsItNextToTheNewCoupon()
    {
        StubDiscounts(DiscountOf("di_promotion", "promotion"));

        await _service.ApplyCouponToSubscriptionAsync("sub_paid", "coupon_new");

        var discounts = _updates.Should().ContainSingle().Subject.Discounts;
        discounts.Select(discount => ((string?)discount.Discount, (string?)discount.Coupon))
            .Should().Equal(("di_promotion", null), (null, "coupon_new"));
    }

    [Fact]
    public async Task ApplyCoupon_NoDiscountYet_SendsTheNewCoupon()
    {
        StubDiscounts();

        await _service.ApplyCouponToSubscriptionAsync("sub_paid", "coupon_new");

        _updates.Should().ContainSingle().Which.Discounts.Should().ContainSingle()
            .Which.Coupon.Should().Be("coupon_new");
    }

    [Fact]
    public async Task ApplyCoupon_SameRewardAgain_LeavesTheDiscountsAsTheyAre()
    {
        StubDiscounts(DiscountOf("di_promotion", "promotion"), DiscountOf("di_reward", "coupon_new"));

        await _service.ApplyCouponToSubscriptionAsync("sub_paid", "coupon_new");

        _updates.Should().BeEmpty();
    }
}
