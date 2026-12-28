using Orbit.Domain.Enums;
using NSubstitute;
using FluentAssertions;
using Orbit.Application.Habits.Services;
using Orbit.Application.Habits.Validators;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Chat;

public sealed class PeriodAnalyticsTests
{
    [Fact]
    public void CompletedHabitsExcludeTasksSlipsDeletedUndoneAndOutsideWindow()
    {
        var from = new DateOnly(2026, 4, 1);
        var user = Guid.NewGuid();
        Habit Create(string title, HabitSchedule schedule = HabitSchedule.Recurring, bool bad = false) =>
            Habit.Create(new HabitCreateParams(schedule, user, title,
                schedule == HabitSchedule.OneTime ? null : FrequencyUnit.Day,
                schedule == HabitSchedule.OneTime ? null : 1, DueDate: from, IsBadHabit: bad)).Value;
        var parent = Create("Parent");
        var child = Create("Child");
        child.SetParentHabitId(parent.Id);
        child.Log(from, advanceDueDate: false);
        var flexible = Create("Flexible", HabitSchedule.Flexible);
        flexible.Log(from, advanceDueDate: false);
        var ended = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user, "Ended", FrequencyUnit.Day, 1,
            DueDate: from, EndDate: from)).Value;
        ended.Log(from);
        var task = Create("Task", HabitSchedule.OneTime);
        task.Log(from);
        var bad = Create("Smoking", bad: true);
        bad.Log(from, advanceDueDate: false);
        var deleted = Create("Deleted");
        deleted.Log(from, advanceDueDate: false);
        deleted.SoftDelete();
        var undone = Create("Undone");
        undone.Log(from, advanceDueDate: false);
        undone.Unlog(from);
        var outside = Create("Outside");
        outside.Log(from.AddDays(-1), advanceDueDate: false);
        outside.Log(from.AddDays(7), advanceDueDate: false);
        var deletedLog = Create("Deleted log");
        deletedLog.Log(from, advanceDueDate: false).Value.SoftDelete();
        var skipped = Create("Skipped", HabitSchedule.Flexible);
        skipped.SkipFlexible(from);

        var (metrics, _) = PeriodAnalyticsCalculator.Calculate(
            [parent, child, child, flexible, ended, task, bad, deleted, undone, outside, deletedLog, skipped],
            new(from, from.AddDays(6)), TimeZoneInfo.Utc, 1);

        PeriodAnalyticsCalculator.Value(metrics, "completedHabits").Should().Be(3);
    }

    [Theory]
    [InlineData("completedHabits", 3, "habits")]
    [InlineData("positiveLogRecords", 3, "records")]
    public async Task QueryCountsIndependentChildrenWithoutChangingLegacyTotals(string metric, int value, string unit)
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        var from = new DateOnly(2026, 4, 1);
        Habit Create(string title) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            user.Id, title, FrequencyUnit.Day, 1, DueDate: from)).Value;
        var parent = Create("Parent");
        var child = Create("Child");
        child.SetParentHabitId(parent.Id);
        var other = Create("Other");
        parent.Log(from, advanceDueDate: false);
        parent.Log(from.AddDays(1), advanceDueDate: false);
        child.Log(from, advanceDueDate: false);
        child.Log(from.AddDays(1), advanceDueDate: false);
        other.Log(from.AddDays(6), advanceDueDate: false);
        other.Log(from.AddDays(-1), advanceDueDate: false);
        var habits = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Habit>>();
        var users = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<User>>();
        users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        habits.FindAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns([parent, child, other]);
        var handler = new GetPeriodAnalyticsQueryHandler(habits, users);

        var result = await handler.Handle(new(user.Id, from, from.AddDays(6), metric,
            BaselineFrom: from.AddDays(-7), BaselineTo: from.AddDays(-1)), default);

        result.IsSuccess.Should().BeTrue();
        result.Value.Total.Value.Should().Be(value);
        result.Value.Total.Unit.Should().Be(unit);
        result.Value.Total.Metrics.CompletedHabits.Should().Be(3);
        result.Value.Total.Metrics.PositiveLogRecords.Should().Be(3);
        var comparison = result.Value.Comparison!;
        comparison.Current.CompletedHabits.Should().Be(3);
        comparison.Baseline.CompletedHabits.Should().Be(1);
        comparison.CurrentValue.Should().Be(value);
        comparison.BaselineValue.Should().Be(1);
        comparison.AbsoluteDelta.Should().Be(2);
        comparison.RelativeDelta.Should().Be(2);
        var filtered = await handler.Handle(new(user.Id, from, from.AddDays(6), "completedHabits", Search: "Child"), default);
        filtered.Value.Total.Value.Should().Be(1);
        var empty = await handler.Handle(new(user.Id, from, from.AddDays(6), "completedHabits", Search: "Missing"), default);
        empty.Value.Total.Value.Should().Be(0);
        new GetPeriodAnalyticsQueryValidator().Validate(new GetPeriodAnalyticsQuery(user.Id, from, from.AddDays(6), "completedHabits"))
            .IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ATotalOfOneHabitNamesThatHabit()
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        var from = new DateOnly(2026, 4, 1);
        Habit Create(string title) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            user.Id, title, FrequencyUnit.Day, 1, DueDate: from)).Value;
        var water = Create("Water");
        var waterBottle = Create("Water bottle");
        var read = Create("Read");
        water.Log(from, advanceDueDate: false);
        var habits = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Habit>>();
        var users = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<User>>();
        users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        var handler = new GetPeriodAnalyticsQueryHandler(habits, users);
        void Returns(params Habit[] rows) => habits.FindAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>()).Returns(rows.ToList());

        Returns(water);
        (await handler.Handle(new(user.Id, from, from.AddDays(6), HabitId: water.Id), default)).Value.Total.HabitTitle.Should().Be("Water");
        Returns(water, read);
        (await handler.Handle(new(user.Id, from, from.AddDays(6), Search: "Water"), default)).Value.Total.HabitTitle.Should().Be("Water");
        Returns(water, waterBottle, read);
        (await handler.Handle(new(user.Id, from, from.AddDays(6), Search: "Water"), default)).Value.Total.HabitTitle.Should().BeNull();
        Returns(water, read);
        (await handler.Handle(new(user.Id, from, from.AddDays(6)), default)).Value.Total.HabitTitle.Should().BeNull();

        var hydrate = Create("Hydrate");
        var subWater = Create("Water");
        subWater.SetParentHabitId(hydrate.Id);
        for (var day = 0; day < 5; day++)
            subWater.Log(from.AddDays(day), advanceDueDate: false);
        Returns(hydrate, subWater);
        var sub = (await handler.Handle(new(user.Id, from, from.AddDays(6), "positiveLogRecords", Search: "Water"), default)).Value.Total;
        new { sub.HabitTitle, sub.Value }.Should().BeEquivalentTo(new { HabitTitle = (string?)null, Value = 0 },
            "the title names the habit that the number counts");
        var completed = (await handler.Handle(new(user.Id, from, from.AddDays(6), "completedHabits", Search: "Water"), default)).Value.Total;
        new { completed.HabitTitle, completed.Value }.Should().BeEquivalentTo(new { HabitTitle = (string?)"Water", Value = 1 });
    }

    [Fact]
    public void CountsKeepRecordsDatesAndScheduleSeparate()
    {
        var day = new DateOnly(2026, 4, 1);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, Guid.NewGuid(), "Read", null, null, day)).Value;
        typeof(Habit).GetProperty(nameof(Habit.CreatedAtUtc))!.SetValue(habit, day.AddDays(-1).ToDateTime(TimeOnly.MinValue));
        habit.LoadScheduleLogsForRead([
            HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, day, 1, 1, DateTime.UnixEpoch),
            HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, day, 1, 2, DateTime.UnixEpoch),
            HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, day.AddDays(1), 1, 1, DateTime.UnixEpoch)]);
        var (metrics, series) = PeriodAnalyticsCalculator.Calculate([habit], new(day, day.AddDays(1)), TimeZoneInfo.Utc, 1);
        metrics.PositiveLogRecords.Should().Be(3);
        metrics.DistinctLoggedDates.Should().Be(2);
        metrics.ScheduledDates.Should().Be(1);
        metrics.MetScheduledDates.Should().Be(1);
        series.Points.Sum(p => p.Completed).Should().Be(1);
        metrics.CurrentStreak.Should().Be(2);
    }

    [Fact]
    public void ASkippedDayOfARepeatingHabitIsNotDue()
    {
        var day = new DateOnly(2026, 12, 20);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Walk", FrequencyUnit.Day, 1, day)).Value;
        typeof(Habit).GetProperty(nameof(Habit.CreatedAtUtc))!.SetValue(habit, day.AddDays(-1).ToDateTime(TimeOnly.MinValue));
        habit.Log(day);
        HabitScheduleService.SkipOccurrence(habit, day.AddDays(1), 1).IsSuccess.Should().BeTrue();
        habit.Log(day.AddDays(2));

        var (metrics, series) = PeriodAnalyticsCalculator.Calculate([habit], new(day, day.AddDays(2)), TimeZoneInfo.Utc, 1, day.AddDays(3));
        var historical = RetrospectiveMetricsCalculator.ComputeHistorical([habit], day, day.AddDays(2), 0, 0, TimeZoneInfo.Utc);

        (metrics.ScheduledDates, metrics.MetScheduledDates, metrics.CompletionRate).Should().Be((2, 2, 100m));
        series.Points.Select(point => point.Scheduled).Should().Equal(1, 0, 1);
        historical.CompletionRate.Should().Be(100);
    }

    [Fact]
    public void NoScheduleKeepsRateNullAndLongWindowsUseWeeks()
    {
        var (metrics, series) = PeriodAnalyticsCalculator.Calculate([], new(new(2026, 1, 1), new(2026, 3, 31)), TimeZoneInfo.Utc, 1);
        metrics.CompletionRate.Should().BeNull();
        series.Granularity.Should().Be("week");
        series.Points.First().StartDate.Should().Be(new DateOnly(2026, 1, 1));
        series.Points.Last().EndDate.Should().Be(new DateOnly(2026, 3, 31));
        series.Points.Should().OnlyContain(p => p.CompletionRate == null);
    }

    [Fact]
    public void RejectsInvalidWindowsAndMetrics()
    {
        var validator = new GetPeriodAnalyticsQueryValidator();
        validator.Validate(new GetPeriodAnalyticsQuery(Guid.NewGuid(), new(2026, 4, 2), new(2026, 4, 1))).IsValid.Should().BeFalse();
        validator.Validate(new GetPeriodAnalyticsQuery(Guid.NewGuid(), new(2026, 4, 1), new(2026, 4, 2), "minutes")).IsValid.Should().BeFalse();
        validator.Validate(new GetPeriodAnalyticsQuery(Guid.NewGuid(), new(2026, 4, 1), new(2026, 4, 2), BaselineFrom: new(2026, 3, 1))).IsValid.Should().BeFalse();
        var act = () => new ReadWindow(new(2026, 4, 2), new(2026, 4, 1));
        act.Should().Throw<ArgumentException>();
    }
    [Theory]
    [InlineData("positiveLogRecords", 1, 2, -1, -0.5)]
    [InlineData("distinctLoggedDates", 1, 1, 0, 0)]
    public async Task ComparisonComesFromActualLogsAndPreservesMetricUnits(string metric, int current, int baseline,
        int delta, decimal relative)
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        var day = new DateOnly(2026, 4, 1);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, user.Id, "Read", null, null, day)).Value;
        habit.LoadScheduleLogsForRead([
            HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, day, 1, 1, DateTime.UnixEpoch),
            HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, day, 1, 2, DateTime.UnixEpoch),
            HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, day.AddDays(1), 1, 1, DateTime.UnixEpoch)]);
        var habits = NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Habit>>();
        var users = NSubstitute.Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<User>>();
        users.GetByIdAsync(user.Id, NSubstitute.Arg.Any<CancellationToken>()).Returns(user);
        habits.FindAsync(NSubstitute.Arg.Any<System.Linq.Expressions.Expression<Func<Habit, bool>>>(),
            NSubstitute.Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), NSubstitute.Arg.Any<CancellationToken>()).Returns([habit]);
        var handler = new GetPeriodAnalyticsQueryHandler(habits, users);
        var result = await handler.Handle(new(user.Id, day.AddDays(1), day.AddDays(1), metric,
            BaselineFrom: day, BaselineTo: day), default);
        result.IsSuccess.Should().BeTrue();
        var comparison = result.Value.Comparison!;
        comparison.CurrentValue.Should().Be(current);
        comparison.BaselineValue.Should().Be(baseline);
        comparison.AbsoluteDelta.Should().Be(delta);
        comparison.RelativeDelta.Should().Be(relative);
        comparison.Unit.Should().Be(metric == "positiveLogRecords" ? "records" : "days");
        var zero = await handler.Handle(new(user.Id, day, day, metric,
            BaselineFrom: day.AddDays(-1), BaselineTo: day.AddDays(-1)), default);
        zero.Value.Comparison!.RelativeDelta.Should().BeNull();
    }

    [Fact]
    public async Task TheTwoRatesOfOneAnswerAgreeForAWeeklyHabit()
    {
        var random = new Random(20261224);
        for (var index = 0; index < 300; index++)
        {
            var user = User.Create("Reader", "reader@example.test").Value;
            var today = new DateOnly(2026, 12, 24).AddDays(-random.Next(60));
            var start = today.AddDays(-random.Next(90));
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Call home",
                FrequencyUnit.Week, 1, DueDate: start,
                CreatedAtUtc: start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))).Value;
            for (var date = start; date <= today; date = date.AddDays(1))
            {
                if (random.Next(7) == 0)
                    habit.Log(date, advanceDueDate: false);
            }

            var metrics = await MetricsOf(user, habit, today);

            if (metrics.Period!.CompletionRate is { } rate)
                Math.Round(rate, 2).Should().Be(metrics.MonthlyCompletionRate, "start {0} today {1}", start, today);
            else
                metrics.HasRate.Should().BeFalse("start {0} today {1}", start, today);
        }
    }

    [Fact]
    public async Task AWeeklyHabitDoneOnOtherDaysOfItsWeekIsFullInBothRates()
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        var start = new DateOnly(2026, 11, 27);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Call home",
            FrequencyUnit.Week, 1, DueDate: start,
            CreatedAtUtc: start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))).Value;
        foreach (var day in new[] { new DateOnly(2026, 11, 29), new(2026, 12, 6), new(2026, 12, 13), new(2026, 12, 20) })
            habit.Log(day, advanceDueDate: false);

        var metrics = await MetricsOf(user, habit, new DateOnly(2026, 12, 24));

        metrics.MonthlyCompletionRate.Should().Be(100);
        metrics.Period!.Should().BeEquivalentTo(new { CompletionRate = 100m, ScheduledDates = 4, MetScheduledDates = 4 });
    }

    [Fact]
    public async Task APeriodThatOpensInTheMiddleOfAWeekReadsTheWholeWeek()
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        var start = new DateOnly(2026, 4, 6);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Call home",
            FrequencyUnit.Week, 1, DueDate: start,
            CreatedAtUtc: start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))).Value;
        habit.LoadScheduleLogsForRead([]);
        var whole = Habit.FromScheduleSnapshot(HabitScheduleSnapshot.FromHabit(habit), user.Id);
        whole.LoadScheduleLogsForRead([HabitLog.FromScheduleRead(Guid.NewGuid(), habit.Id, start, 1, 1, DateTime.UnixEpoch)]);
        var habits = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Habit>>();
        var users = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<User>>();
        users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        habits.FindAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>()).Returns([habit], [whole]);

        var result = await new GetPeriodAnalyticsQueryHandler(habits, users)
            .Handle(new(user.Id, start.AddDays(2), start.AddDays(6), "metScheduledDates"), default);

        result.Value.Total.Value.Should().Be(1);
    }

    private static async Task<HabitMetrics> MetricsOf(User user, Habit habit, DateOnly today)
    {
        var habits = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<Habit>>();
        var users = Substitute.For<Orbit.Domain.Interfaces.IGenericRepository<User>>();
        users.GetByIdAsync(user.Id, Arg.Any<CancellationToken>()).Returns(user);
        Orbit.Tests.Shared.RepositoryProjections.HabitReads(habits);
        habits.FindAsync(Arg.Any<System.Linq.Expressions.Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>()).Returns([habit]);
        var handler = new GetHabitMetricsQueryHandler(habits, users, Substitute.For<Orbit.Domain.Interfaces.IUserDateService>());
        return (await handler.Handle(new(user.Id, habit.Id, AsOf: today), default)).Value;
    }
}
