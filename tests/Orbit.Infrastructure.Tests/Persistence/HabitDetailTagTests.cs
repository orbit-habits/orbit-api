using FluentAssertions;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class HabitDetailTagTests
{
    private static readonly DateOnly Today = new(2026, 7, 1);

    [Fact]
    public async Task DetailReads_SendTheTagsOfASubHabitOrNull_NeverAnEmptyListThatWasNotLoaded()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("Detail User", "detail-tags@example.com").Value;
        var parent = CreateHabit(user.Id, "Parent", null);
        var child = CreateHabit(user.Id, "Child", parent.Id);
        var grandchild = CreateHabit(user.Id, "Grandchild", child.Id);
        var tag = Tag.Create(user.Id, "Health", "#7c3aed").Value;
        child.AddTag(tag);
        grandchild.AddTag(tag);
        factory.Context.Users.Add(user);
        factory.Context.Tags.Add(tag);
        factory.Context.Habits.AddRange(parent, child, grandchild);
        await factory.Context.SaveChangesAsync();
        factory.Context.ChangeTracker.Clear();
        var habits = new GenericRepository<Habit>(factory.Context);
        var logs = new GenericRepository<HabitLog>(factory.Context);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var reminders = Substitute.For<IRepeatReminderReader>();

        var detail = await new GetHabitByIdQueryHandler(habits, logs, dates, reminders)
            .Handle(new GetHabitByIdQuery(user.Id, parent.Id), CancellationToken.None);
        var full = await new GetHabitFullDetailQueryHandler(
                habits, logs, new GenericRepository<User>(factory.Context), dates, reminders)
            .Handle(new GetHabitFullDetailQuery(user.Id, parent.Id), CancellationToken.None);

        var loaded = detail.Value.Children.Should().ContainSingle().Subject;
        loaded.Tags.Should().ContainSingle().Which.Name.Should().Be("Health");
        loaded.Children.Should().ContainSingle().Which.Tags.Should().ContainSingle();
        var notLoaded = full.Value.Habit.Children.Should().ContainSingle().Subject;
        notLoaded.Tags.Should().BeNull();
        notLoaded.Children.Should().ContainSingle().Which.Tags.Should().BeNull();
    }

    private static Habit CreateHabit(Guid userId, string title, Guid? parentId) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, title, FrequencyUnit.Day, 1,
            DueDate: Today, ParentHabitId: parentId)).Value;
}
