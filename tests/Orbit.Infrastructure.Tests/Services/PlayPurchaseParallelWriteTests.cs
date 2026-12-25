using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Subscriptions.Commands;
using Orbit.Application.Subscriptions.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public class PlayPurchaseParallelWriteTests
{
    [Fact]
    public async Task Verify_AnotherRequestWritesTheAccountDuringTheGoogleCall_KeepsBothWrites()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var user = User.Create("Alex", "parallel@example.com").Value;
        database.Context.Users.Add(user);
        await database.Context.SaveChangesAsync();
        var stripeExpiry = DateTime.UtcNow.AddMonths(6);
        var play = Substitute.For<IPlayBillingService>();
        play.VerifyAsync("orbit_pro", "play_token", Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            using var other = database.CreateContext();
            (await other.Users.SingleAsync()).SetStripeSubscription("sub_parallel", stripeExpiry);
            await other.SaveChangesAsync();
            return (PlaySubscriptionState?)new PlaySubscriptionState(true, DateTime.UtcNow.AddMonths(1), SubscriptionInterval.Monthly,
                false, "orbit_pro", null, user.Id.ToString());
        });

        using (var context = database.CreateContext())
        {
            var handler = new VerifyPlayPurchaseCommandHandler(
                new GenericRepository<User>(context), new UnitOfWork(context, new DatabaseConnectionSettings()), play,
                Substitute.For<IPlayReferralCouponConsumer>(), new GenericRepository<PendingCouponCancellation>(context),
                Options.Create(new GooglePlaySettings { ProductId = "orbit_pro" }),
                NullLogger<VerifyPlayPurchaseCommandHandler>.Instance);

            var result = await handler.Handle(
                new VerifyPlayPurchaseCommand(user.Id, "orbit_pro", "play_token"), CancellationToken.None);

            result.IsSuccess.Should().BeTrue();
            result.Value.Source.Should().Be("stripe");
        }

        using var stored = database.CreateContext();
        var account = await stored.Users.SingleAsync();
        account.StripeSubscriptionId.Should().Be("sub_parallel");
        account.PlayPurchaseToken.Should().Be("play_token");
        account.SubscriptionSource.Should().Be(SubscriptionSource.Stripe);
        account.PlanExpiresAt.Should().Be(stripeExpiry);
    }
}
