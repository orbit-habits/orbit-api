using FluentAssertions;
using Orbit.Application.Goals.Queries;
using Orbit.Domain.Entities;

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
}
