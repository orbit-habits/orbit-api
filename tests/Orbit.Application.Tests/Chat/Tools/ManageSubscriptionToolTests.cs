using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Subscriptions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public class ManageSubscriptionToolTests
{
    [Fact]
    public async Task ExecuteAsync_CheckoutAndPortal_ForwardEachCallerAndRequestedInterval()
    {
        using var app = new ChatToolPipeline();
        var second = User.Create("Blair", "blair@example.com").Value;
        app.UserList.Add(second);
        var tool = new ManageSubscriptionTool(app.Mediator);
        foreach (var user in new[] { app.User, second })
        {
            user.SetStripeCustomerId($"cus_{user.Id}");
            app.Billing.CreateCheckoutSessionAsync(user.StripeCustomerId!, "price_yearly_usd", app.Stripe.SuccessUrl,
                app.Stripe.CancelUrl, user.Id, null, Arg.Any<CancellationToken>()).Returns("https://checkout");
            app.Billing.CreatePortalSessionAsync(user.StripeCustomerId!, "https://useorbit.org/billing",
                Arg.Any<CancellationToken>()).Returns("https://portal");
            (await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "create_checkout", interval = "yearly" }), user.Id, default))
                .Payload.Should().Be(new CheckoutResponse("https://checkout"));
            (await tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { action = "create_portal" }), user.Id, default))
                .Payload.Should().Be(new PortalResponse("https://portal"));
        }
    }
}
