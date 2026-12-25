using FluentAssertions;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;

namespace Orbit.Infrastructure.Tests.Persistence;

public partial class SlimAnswerReadTests
{
    [Fact]
    public Task HabitMetrics_ReadsNoNote() => SameForSmallAndLarge(async account =>
    {
        var result = await new GetHabitMetricsQueryHandler(account.Repository<Habit>(), account.Repository<User>(), account.Dates)
            .Handle(new(account.User.Id, account.Habits[0].Id), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.TotalCompletions.Should().Be(5);
        result.Value.CurrentStreak.Should().Be(5);
        result.Value.LastCompletedDate.Should().Be(Today);
    });

    [Fact]
    public Task HabitDetail_ReadsNoNoteForItsSubHabits() => SameForSmallAndLarge(async account =>
    {
        var result = await new GetHabitByIdQueryHandler(account.Repository<Habit>(), account.Repository<HabitLog>(), account.Dates, account.Reminders)
            .Handle(new(account.User.Id, account.Habits[0].Id), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Children.Should().HaveCount(2);
    });

    [Fact]
    public async Task HabitDetail_NamesTheParentWithoutItsDescription()
    {
        using var account = await Account.Create(3);

        var result = await new GetHabitByIdQueryHandler(account.Repository<Habit>(), account.Repository<HabitLog>(), account.Dates, account.Reminders)
            .Handle(new(account.User.Id, account.Habits[1].Id), default);

        result.Value.ParentTitle.Should().Be("Habit 0");
        account.Counter.Commands.Where(command => command.Sql.Contains("\"Title\"", StringComparison.Ordinal)
            && !command.Sql.Contains("\"Description\"", StringComparison.Ordinal)).Should().ContainSingle();
    }
}
