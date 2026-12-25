using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Persistence;

public partial class SlimAnswerReadTests
{
    [Fact]
    public Task Retrospective_ReadsNoNote() => SameForSmallAndLarge(async account =>
    {
        var gate = Substitute.For<IPayGateService>();
        gate.CanUseRetrospective(account.User.Id, Arg.Any<CancellationToken>()).Returns(Result.Success());
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var result = await new GetRetrospectiveQueryHandler(account.Repository<Habit>(), gate, Substitute.For<IRetrospectiveService>(),
                Substitute.For<IUserStreakService>(), account.Dates, cache)
            .Handle(new(account.User.Id, Today.AddDays(-9), Today, "month", "en", false), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Metrics.TotalCompletions.Should().Be((account.Habits.Count - 2) * 5, "the totals count top habits only");
    });

    [Fact]
    public Task Recap_ReadsNoNote() => SameForSmallAndLarge(async account =>
    {
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddMediatR(options => options.RegisterServicesFromAssemblyContaining<GetRecapQuery>())
            .AddSingleton(account.Repository<Habit>())
            .AddSingleton(account.Repository<Goal>())
            .AddSingleton(account.Repository<User>())
            .AddSingleton(Substitute.For<IUserStreakService>())
            .AddSingleton(Substitute.For<IClosedMonthRecapStore>())
            .AddSingleton(Substitute.For<IUnitOfWork>())
            .AddSingleton(Options.Create(new FrontendSettings { BaseUrl = "https://example.test" }))
            .BuildServiceProvider();

        var result = await provider.GetRequiredService<IMediator>()
            .Send(new GetRecapQuery(account.User.Id, Today.AddDays(-9), Today, "month"));

        result.IsSuccess.Should().BeTrue();
        result.Value.Metrics.TotalCompletions.Should().Be((account.Habits.Count - 2) * 5, "the totals count top habits only");
    });
}
