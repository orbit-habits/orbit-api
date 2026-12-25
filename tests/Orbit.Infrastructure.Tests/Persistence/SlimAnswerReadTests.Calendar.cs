using FluentAssertions;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Persistence;

public partial class SlimAnswerReadTests
{
    [Fact]
    public Task CalendarMonth_ReadsNoNoteAndNoGoalDescription() => SameForSmallAndLarge(async account =>
    {
        var result = await new GetCalendarMonthQueryHandler(account.Repository<Habit>(), account.Dates,
                Substitute.For<IUnitOfWork>(), account.Reminders)
            .Handle(new(account.User.Id, Today.AddDays(-14), Today.AddDays(15)), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Habits.Should().HaveCount(account.Habits.Count - 2)
            .And.OnlyContain(habit => habit.LinkedGoals!.Single().Title == "Finish" && habit.LinkedGoals!.Single().Id == account.Goal.Id);
        result.Value.Logs.Values.Sum(logs => logs.Count).Should().Be(account.Habits.Count * 5);
        account.Counter.Commands.Where(command => command.Sql.Contains("\"Goals\"", StringComparison.Ordinal)).Should().ContainSingle()
            .Which.Sql.Should().NotContain("\"Description\"");
    });
}
