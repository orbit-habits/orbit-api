using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public class ProfileReadCountTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task Profile_ReadsTheUserOnceAndKeepsTheFlagsOfThePlan(bool pro, bool freeTier, bool canViewGamification)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var user = User.Create("Profile", "profile-reads@example.com").Value;
        user.StartTrial(DateTime.UtcNow.AddDays(-1));
        if (pro) user.GrantLifetimePro();
        factory.Context.Users.Add(user);
        factory.Context.AppFeatureFlags.Add(AppFeatureFlag.Create("plan-test", true, "Pro"));
        (await factory.Context.AppFeatureFlags.SingleAsync(flag => flag.Key == FeatureFlagKeys.GamificationFreeTier)).SetEnabled(freeTier);
        await factory.Context.SaveChangesAsync();
        using var db = factory.CreateContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var flags = new FeatureFlagService(db, cache, Substitute.For<IHostEnvironment>(), new ConfigurationBuilder().Build());
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 3));
        var users = new GenericRepository<User>(db);
        var handler = new GetProfileQueryHandler(users, new GenericRepository<ApiKey>(db), new GenericRepository<StreakFreeze>(db),
            Substitute.For<IHabitLogReader>(), new ProfileStreakServices(dates, Substitute.For<IUserStreakService>()), flags,
            new PayGateService(new GenericRepository<Habit>(db), users, new AppConfigService(db, cache), dates, flags));
        counter.Reset();

        var profile = await handler.Handle(new GetProfileQuery(user.Id), default);

        counter.Commands.Count(command => command.Sql.Contains("FROM \"Users\"")).Should().Be(1);
        profile.Value.CanViewGamification.Should().Be(canViewGamification);
        var keys = (await flags.GetEnabledKeysForUsersAsync([user]))[user.Id];
        keys.Should().Equal(await flags.GetEnabledKeysForUserAsync(user.Id));
        keys.Contains("plan-test").Should().Be(pro);
    }
}
