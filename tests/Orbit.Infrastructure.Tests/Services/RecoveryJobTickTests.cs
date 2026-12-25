using FluentAssertions;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orbit.Application.Auth.Jobs;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class RecoveryJobTickTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly IBillingService _stripe = Substitute.For<IBillingService>();
    private readonly IReferralRewardService _rewards = Substitute.For<IReferralRewardService>();

    public RecoveryJobTickTests()
    {
        _stripe.GetSubscriptionDetailsAsync("sub_owed", Arg.Any<CancellationToken>())
            .Returns(new BillingSubscriptionDetails("active", _clock.GetUtcNow().UtcDateTime.AddDays(20), false, SubscriptionInterval.Monthly, 1000, "usd", null));
    }

    [PostgresFact]
    public Task OneTick_DueOwedCancellationAndDueCoupon_ClearsBoth() => PostgresTestDatabase.WithDatabase(async database =>
    {
        database.PendingCouponCancellations.Add(PendingCouponCancellation.Create(Guid.NewGuid(), "coupon_due"));
        await SeedOwedCancellationAsync(database);
        await using var services = Services(database);

        await ScanOwedCancellationsAsync(services);
        using var recovery = new DurableDeliveryRecoveryService(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<DurableDeliveryRecoveryService>.Instance);
        await recovery.RunAsync(default);

        (await database.OwedSubscriptionCancellations.AnyAsync()).Should().BeFalse();
        (await database.PendingCouponCancellations.AnyAsync()).Should().BeFalse();
        await AssertProviderCancellationsAsync(1);
        await _rewards.Received(1).CancelCouponAsync("coupon_due", Arg.Any<CancellationToken>());
    });

    [PostgresFact]
    public Task FailedOwedCancellation_NextTick_TriesAgainAndClearsTheDebt() => PostgresTestDatabase.WithDatabase(async database =>
    {
        await SeedOwedCancellationAsync(database);
        _stripe.SetSubscriptionCancelAtPeriodEndAsync("sub_owed", true, Arg.Any<CancellationToken>(), Arg.Any<string?>())
            .Returns(Task.FromException(new BillingProviderException("unavailable")), Task.CompletedTask);
        await using var services = Services(database);

        await ScanOwedCancellationsAsync(services);
        (await database.OwedSubscriptionCancellations.AsNoTracking().SingleAsync()).Attempts.Should().Be(1);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await ScanOwedCancellationsAsync(services);

        (await database.OwedSubscriptionCancellations.AnyAsync()).Should().BeFalse();
        await AssertProviderCancellationsAsync(2);
    });

    [PostgresFact]
    public Task TwoTicksThatReadTheSameDueRow_CancelOnce() => PostgresTestDatabase.WithDatabase(async database =>
    {
        await SeedOwedCancellationAsync(database);
        using var bothReadTheRow = new Barrier(2);
        await using var services = Services(database, () => bothReadTheRow.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue());

        await Task.WhenAll(
            Task.Run(() => ScanOwedCancellationsAsync(services)),
            Task.Run(() => ScanOwedCancellationsAsync(services)));

        bothReadTheRow.CurrentPhaseNumber.Should().Be(1);
        (await database.OwedSubscriptionCancellations.AnyAsync()).Should().BeFalse();
        await AssertProviderCancellationsAsync(1);
    });

    private async Task SeedOwedCancellationAsync(OrbitDbContext database)
    {
        database.OwedSubscriptionCancellations.Add(OwedSubscriptionCancellation.Create(
            SubscriptionSource.Stripe, "sub_owed", _clock.GetUtcNow().UtcDateTime));
        await database.SaveChangesAsync();
    }

    private async Task ScanOwedCancellationsAsync(IServiceProvider services)
    {
        using var service = new OwedSubscriptionCancellationService(services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OwedSubscriptionCancellationService>.Instance, _clock);
        await service.RunAsync(default);
    }

    private Task AssertProviderCancellationsAsync(int count) =>
        _stripe.Received(count).SetSubscriptionCancelAtPeriodEndAsync("sub_owed", true, Arg.Any<CancellationToken>(), Arg.Any<string?>());

    private ServiceProvider Services(OrbitDbContext database, Action? beforeAttempt = null)
    {
        var options = new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql(database.Database.GetConnectionString(), npgsql => npgsql.EnableRetryOnFailure()).Options;
        return new ServiceCollection()
            .AddScoped(_ => new OrbitDbContext(options))
            .AddScoped<IUnitOfWork>(scope => new UnitOfWork(scope.GetRequiredService<OrbitDbContext>(), new DatabaseConnectionSettings()))
            .AddScoped(scope =>
            {
                beforeAttempt?.Invoke();
                return new OwedSubscriptionCancellationJob(
                    new GenericRepository<OwedSubscriptionCancellation>(scope.GetRequiredService<OrbitDbContext>()),
                    scope.GetRequiredService<IUnitOfWork>(), _stripe, Substitute.For<IPlayBillingService>(),
                    Options.Create(new GooglePlaySettings()), NullLogger<OwedSubscriptionCancellationJob>.Instance, _clock);
            })
            .AddSingleton(Substitute.For<IBackgroundJobClient>())
            .AddSingleton(_rewards)
            .BuildServiceProvider();
    }
}
