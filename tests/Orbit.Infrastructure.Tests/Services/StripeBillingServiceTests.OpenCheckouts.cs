using FluentAssertions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orbit.Application.Common;
using Stripe;
using Stripe.Checkout;

namespace Orbit.Infrastructure.Tests.Services;

public partial class StripeBillingServiceTests
{
    [Theory]
    [InlineData("price_monthly", "price_monthly", 600)]
    [InlineData("price_monthly", "price_yearly", 600)]
    [InlineData("price_monthly", "price_yearly", 0)]
    public async Task Checkout_OpenedAgain_LeavesOnePageToPay(string firstPrice, string secondPrice, int secondsBetween)
    {
        await OpenAsync(firstPrice);
        _clock.Now = _clock.Now.AddSeconds(secondsBetween);
        var second = await OpenAsync(secondPrice);

        _pages.OpenUrls.Should().Equal(second);
    }

    [Fact]
    public async Task Checkout_BackToTheFirstPlanInTheSameMinute_OpensAPageThatCanBePaid()
    {
        var firstMonthly = await OpenAsync("price_monthly");
        var firstYearly = await OpenAsync("price_yearly");
        var secondMonthly = await OpenAsync("price_monthly");
        var secondYearly = await OpenAsync("price_yearly");

        new[] { firstMonthly, firstYearly, secondMonthly, secondYearly }.Should().OnlyHaveUniqueItems();
        _pages.OpenUrls.Should().Equal(secondYearly);
    }

    [Fact]
    public async Task Checkout_DoubleTap_KeepsTheSameOpenPage()
    {
        var first = await OpenAsync("price_monthly");
        var second = await OpenAsync("price_monthly");

        second.Should().Be(first);
        _pages.OpenUrls.Should().Equal(first);
    }

    [Fact]
    public async Task Checkout_TapRightAfterThePayment_MakesNoSecondPage()
    {
        var paid = await OpenAsync("price_monthly");
        _pages.Pay(paid);

        (await OpenAsync("price_monthly")).Should().Be(paid);
        _pages.OpenUrls.Should().BeEmpty();
    }

    [Fact]
    public async Task Checkout_OlderPagePaidAtTheSameMoment_IsNotAnError()
    {
        var older = await OpenAsync("price_monthly");
        _clock.Now = _clock.Now.AddMinutes(10);
        _pages.BeforeExpire = _ => _pages.Pay(older);

        var newer = await OpenAsync("price_monthly");

        _pages.OpenUrls.Should().Equal(newer);
    }

    [Fact]
    public async Task Checkout_OlderPageStaysOpen_GivesNoSecondPage()
    {
        await OpenAsync("price_monthly");
        _clock.Now = _clock.Now.AddMinutes(10);
        _pages.Service.ExpireAsync(Arg.Any<string>(), Arg.Any<SessionExpireOptions>(), Arg.Any<RequestOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new StripeException(System.Net.HttpStatusCode.Forbidden, new StripeError(), "no permission"));

        await _service.Invoking(_ => OpenAsync("price_monthly")).Should().ThrowAsync<BillingProviderException>();
    }

    private Task<string> OpenAsync(string price) => _service.CreateCheckoutSessionAsync(
        "cus_test", price, SuccessUrl, CancelUrl, UserId, null, CancellationToken.None);
}
