using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Goals.Queries;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Persistence;

public partial class SlimAnswerReadTests
{
    [Fact]
    public Task GoalDetail_ReadsNoHabitNote() => SameForSmallAndLarge(async account =>
    {
        var result = await new GetGoalByIdQueryHandler(account.Repository<Goal>(), account.Dates)
            .Handle(new(account.User.Id, account.Goal.Id), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.CurrentValue.Should().Be(account.Habits.Count * 5);
        result.Value.LinkedHabits.Should().HaveCount(account.Habits.Count);
        account.Counter.Commands.Sum(command => command.Rows).Should().BeLessThan(3 * account.Habits.Count);
    });

    [Fact]
    public Task GoalDetailWithMetrics_ReadsNoHabitNote() => SameForSmallAndLarge(async account =>
    {
        var result = await new GetGoalDetailQueryHandler(account.Repository<Goal>(), account.Dates)
            .Handle(new(account.User.Id, account.Goal.Id), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Metrics.HabitAdherence.Should().HaveCount(account.Habits.Count)
            .And.OnlyContain(habit => habit.CurrentStreak == 5);
    });

    [Fact]
    public Task GoalMetrics_ReadsNoHabitNote() => SameForSmallAndLarge(async account =>
    {
        var result = await new GetGoalMetricsQueryHandler(account.Repository<Goal>(), account.Dates, Syncer(account))
            .Handle(new(account.User.Id, account.Goal.Id), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.HabitAdherence.Should().HaveCount(account.Habits.Count)
            .And.OnlyContain(habit => habit.CurrentStreak == 5);
    });

    /// <summary>The second goal has the same habits, so a row that comes back once for each goal would double each log.</summary>
    [Fact]
    public Task GoalReview_ReadsNoHabitNote() => SameForSmallAndLarge(async account =>
    {
        var other = Goal.Create(new Goal.CreateGoalParams(account.User.Id, "Second", 500, "times")).Value;
        account.Database.Goals.Add(other);
        foreach (var habit in await account.Database.Habits.ToListAsync())
            habit.AddGoal(other);
        await account.Database.SaveChangesAsync();
        account.Database.ChangeTracker.Clear();
        account.Counter.Reset();
        var gate = Substitute.For<IPayGateService>();
        gate.TryConsumeAiMessage(account.User.Id, Arg.Any<IUnitOfWork>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        string? context = null;
        var model = Substitute.For<IGoalReviewService>();
        model.GenerateReviewAsync(Arg.Do<string>(text => context = text), "en", Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<string>?>())
            .Returns(Result.Success("Review"));
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var result = await new GetGoalReviewQueryHandler(account.Repository<Goal>(), gate, Substitute.For<IUnitOfWork>(), model,
            account.Dates, Syncer(account), cache).Handle(new(account.User.Id, "en"), default);

        result.IsSuccess.Should().BeTrue();
        context!.Split('\n').Count(line => line.EndsWith("| Streak: 5d", StringComparison.Ordinal)).Should().Be(2 * account.Habits.Count);
        account.Counter.Commands.Where(command => command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal) && command.Rows > 2)
            .Should().ContainSingle().Which.Rows.Should().Be(5 * account.Habits.Count);
    });

    private static GoalProgressReadSyncer Syncer(Account account) => new(account.Repository<Goal>(), account.Dates);
}
