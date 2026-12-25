using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>
/// The widget shows today or tomorrow. It reads the logs of those days, and older logs only for a habit
/// with an open day before today.
/// </summary>
public class HabitWidgetLogReadTests
{
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly LastFriday = Monday.AddDays(-3);
    private static readonly DateOnly FridayBefore = Monday.AddDays(-10);

    private readonly CountingDbCommandInterceptor _counter = new();

    /// <summary>One habit for each case, and what the widget shows for it on <see cref="Monday"/>.</summary>
    private static readonly Dictionary<string, (string Answer, Func<Guid, Habit> Create)> Cases = new()
    {
        ["due today"] = ("today open", id => NewHabit(id, FrequencyUnit.Day, Monday)),
        ["due today and logged"] = ("tomorrow open", id => Logged(NewHabit(id, FrequencyUnit.Day, Monday), Monday)),
        ["due today, logged today and tomorrow"] =
            ("tomorrow done", id => Logged(NewHabit(id, FrequencyUnit.Day, Monday), Monday, Monday.AddDays(1))),
        ["due today and skipped"] = ("today open", id => NewHabit(id, FrequencyUnit.Day, Monday)),
        ["missed"] = ("today overdue", id => NewHabit(id, FrequencyUnit.Week, LastFriday)),
        ["missed with no scheduled start"] = ("today overdue", id => NewHabit(id, FrequencyUnit.Week, LastFriday)),
        ["missed day has a log"] = ("hidden", id => Logged(NewHabit(id, FrequencyUnit.Week, LastFriday), LastFriday)),
        ["missed day has a skip"] = ("hidden", id => NewHabit(id, FrequencyUnit.Week, LastFriday)),
        ["first missed day has a log, second has none"] =
            ("today overdue", id => Logged(NewHabit(id, FrequencyUnit.Week, FridayBefore), FridayBefore)),
        ["both missed days have a log"] =
            ("hidden", id => Logged(NewHabit(id, FrequencyUnit.Week, FridayBefore), FridayBefore, LastFriday)),
        ["missed occurrence was moved"] = ("today overdue", id => MovedToSaturday(NewHabit(id, FrequencyUnit.Week, LastFriday))),
        ["moved occurrence has a log"] =
            ("hidden", id => Logged(MovedToSaturday(NewHabit(id, FrequencyUnit.Week, LastFriday)), LastFriday.AddDays(1))),
        ["missed before the read range"] = ("today overdue", BeforeTheReadRange),
        ["missed before the read range, with a log"] =
            ("hidden", id => Logged(BeforeTheReadRange(id), Monday.AddDays(-AppConstants.MaxReadRangeDays - 1))),
        ["one-time task from last week"] = ("today overdue",
            id => Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, id, "Habit", null, null, LastFriday)).Value),
        ["habit to avoid with a slip yesterday"] = ("today open", id => Logged(ToAvoid(id), Monday.AddDays(-1))),
        ["habit to avoid with a slip today"] = ("tomorrow open", id => Logged(ToAvoid(id), Monday)),
        ["flexible day, logged yesterday"] = ("today open", id => Logged(Flexible(id, FrequencyUnit.Day), Monday.AddDays(-1))),
        ["flexible week, logged earlier in the window"] =
            ("today open", id => Logged(Flexible(id, FrequencyUnit.Week), Monday.AddDays(-1))),
        ["flexible month, logged earlier in the window"] =
            ("today open", id => Logged(Flexible(id, FrequencyUnit.Month), Monday.AddDays(-10))),
        ["flexible year, logged earlier in the window"] =
            ("today open", id => Logged(Flexible(id, FrequencyUnit.Year), Monday.AddDays(-100))),
        ["flexible week, logged today"] = ("tomorrow open", id => Logged(Flexible(id, FrequencyUnit.Week), Monday))
    };

    public static IEnumerable<object[]> CaseNames => Cases.Keys.Select(name => new object[] { name });

    [Theory]
    [MemberData(nameof(CaseNames))]
    public async Task Widget_AnswersFromTheLogsOfTheShownAndOpenDays(string habitCase)
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var db = factory.Context;
        var user = User.Create("Widget", "widget-cases@example.test").Value;
        user.SetWeekStartDay(0);
        var (expected, create) = Cases[habitCase];
        var habit = create(user.Id);
        db.Users.Add(user);
        db.Habits.Add(habit);
        if (SkippedDay(habitCase) is { } skipped)
            db.HabitLogs.Add(HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, skipped, 0, 0, DateTime.UtcNow));
        await db.SaveChangesAsync();
        if (habitCase == "missed with no scheduled start")
            await db.Habits.ExecuteUpdateAsync(update => update.SetProperty(item => item.ScheduledStartDate, (DateOnly?)null));

        var widget = await ReadAsync(db, user);

        var shown = widget.Items.SingleOrDefault();
        var answer = shown is null ? "hidden"
            : $"{(widget.DayOffset == 0 ? "today" : "tomorrow")} {(shown.IsCompleted ? "done" : shown.IsOverdue ? "overdue" : "open")}";
        answer.Should().Be(expected);
    }

    [Fact]
    public async Task Widget_LongHistory_ReadsOneRowForEachShownLogAndTheOpenDaysOnly()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var db = factory.Context;
        var user = User.Create("Widget", "widget-rows@example.test").Value;
        db.Users.Add(user);
        for (var index = 0; index < 5; index++)
        {
            var daily = NewHabit(user.Id, FrequencyUnit.Day, Monday.AddDays(-200));
            for (var day = -200; day <= (index == 0 ? 0 : -1); day++)
                daily.Log(Monday.AddDays(day)).IsSuccess.Should().BeTrue();
            db.Habits.Add(daily);
        }
        db.Habits.Add(Cases["first missed day has a log, second has none"].Create(user.Id));
        await db.SaveChangesAsync();

        var widget = await ReadAsync(db, user);

        widget.Items.Should().HaveCount(6);
        var logReads = _counter.Commands.Where(command => command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal)).ToList();
        logReads.Should().ContainSingle();
        logReads[0].Rows.Should().Be(2);
    }

    [Fact]
    public async Task Widget_TwoLateHabits_ReadsFromTheOldestOpenDay()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var db = factory.Context;
        var user = User.Create("Widget", "widget-late@example.test").Value;
        var late = NewHabit(user.Id, FrequencyUnit.Week, LastFriday);
        var upToDate = Logged(NewHabit(user.Id, FrequencyUnit.Week, FridayBefore), FridayBefore, LastFriday);
        db.Users.Add(user);
        db.Habits.Add(late);
        await db.SaveChangesAsync();
        db.Habits.Add(upToDate);
        await db.SaveChangesAsync();

        var widget = await ReadAsync(db, user);

        widget.Items.Should().ContainSingle();
        widget.Items[0].Id.Should().Be(late.Id);
        widget.Items[0].IsOverdue.Should().BeTrue();
    }

    [Fact]
    public async Task Widget_Children_ReadTheirOwnLogs()
    {
        using var factory = new SqliteOrbitDbContextFactory(_counter);
        var db = factory.Context;
        var user = User.Create("Widget", "widget-children@example.test").Value;
        var parent = NewHabit(user.Id, FrequencyUnit.Day, Monday);
        var done = Logged(NewHabit(user.Id, FrequencyUnit.Day, Monday, parent.Id), Monday);
        var late = NewHabit(user.Id, FrequencyUnit.Week, LastFriday, parent.Id);
        var upToDate = Logged(NewHabit(user.Id, FrequencyUnit.Week, LastFriday, parent.Id), LastFriday);
        db.Users.Add(user);
        db.Habits.AddRange(parent, done, late, upToDate);
        await db.SaveChangesAsync();

        var widget = await ReadAsync(db, user);

        widget.Items.Should().ContainSingle();
        widget.Items[0].Children.Select(child => (child.Id, child.IsCompleted, child.IsOverdue))
            .Should().BeEquivalentTo([(done.Id, true, false), (late.Id, false, true)]);
    }

    private async Task<HabitWidgetResponse> ReadAsync(OrbitDbContext db, User user)
    {
        db.ChangeTracker.Clear();
        _counter.Reset();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Monday);
        var result = await new GetHabitWidgetQueryHandler(new GenericRepository<Habit>(db), new GenericRepository<HabitLog>(db),
            new GenericRepository<User>(db), dates, new UnitOfWork(db, new DatabaseConnectionSettings()))
            .Handle(new GetHabitWidgetQuery(user.Id), CancellationToken.None);
        result.IsSuccess.Should().BeTrue(result.Error);
        return result.Value;
    }

    private static DateOnly? SkippedDay(string habitCase) => habitCase switch
    {
        "due today and skipped" => Monday,
        "missed day has a skip" => LastFriday,
        _ => null
    };

    private static Habit NewHabit(Guid userId, FrequencyUnit unit, DateOnly due, Guid? parentId = null) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Habit", unit, 1, due, ParentHabitId: parentId)).Value;

    private static Habit BeforeTheReadRange(Guid userId) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Habit", FrequencyUnit.Day,
            AppConstants.MaxReadRangeDays + 34, Monday.AddDays(-AppConstants.MaxReadRangeDays - 1))).Value;

    private static Habit ToAvoid(Guid userId) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, "Habit", FrequencyUnit.Day, 1,
            Monday.AddDays(-20), IsBadHabit: true)).Value;

    private static Habit Flexible(Guid userId, FrequencyUnit unit) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, userId, "Habit", unit, 3, Monday.AddDays(-150))).Value;

    private static Habit Logged(Habit habit, params DateOnly[] days)
    {
        foreach (var day in days)
            habit.Log(day, advanceDueDate: false).IsSuccess.Should().BeTrue();
        return habit;
    }

    private static Habit MovedToSaturday(Habit habit)
    {
        habit.MoveOccurrenceTo(LastFriday.AddDays(1)).IsSuccess.Should().BeTrue();
        return habit;
    }
}
