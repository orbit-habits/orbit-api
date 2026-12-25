using FluentAssertions;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public partial class SlimAnswerReadTests
{
    [Fact]
    public Task GeneralHabits_ReadNoNote() => SameForSmallAndLarge(async account =>
    {
        for (var index = 0; index < account.Habits.Count; index++)
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.General, account.User.Id, "Any day " + index, null, null, Today)).Value;
            if (index % 3 == 0) habit.Log(Today, "Private note").IsSuccess.Should().BeTrue();
            if (index % 3 == 1) habit.Log(Today.AddDays(-1), "Private note").IsSuccess.Should().BeTrue();
            account.Database.Habits.Add(habit);
        }
        await account.Database.SaveChangesAsync();
        account.Database.ChangeTracker.Clear();
        account.Counter.Reset();

        var result = await new GetHabitScheduleQueryHandler(account.Repository<Habit>(), Substitute.For<IHabitScheduleLogReader>(),
            Substitute.For<IHabitSchedulePageLoader>(), account.Dates, Substitute.For<IUnitOfWork>(), account.Reminders)
            .Handle(new(account.User.Id, IsGeneral: true, PageSize: 200), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Items.Should().HaveCount(account.Habits.Count);
        result.Value.Items.Count(item => item.IsCompleted).Should().Be(2 * account.Habits.Count / 3);
    });
}
