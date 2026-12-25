using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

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

    /// <summary>A bad habit that became a good one keeps its old slips, and a slip is never a completion.</summary>
    [Fact]
    public async Task HabitMetrics_CountsNoOldSlipAsACompletedHabit()
    {
        using var account = await Account.Create(1);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, account.User.Id, "Coffee", FrequencyUnit.Day, 1,
            Today.AddDays(-9), IsBadHabit: true)).Value;
        habit.Log(Today, advanceDueDate: false).IsSuccess.Should().BeTrue();
        account.Database.Habits.Add(habit);
        await account.Database.SaveChangesAsync();
        habit.Update(new HabitUpdateParams(HabitSchedule.Recurring, "Coffee", null, FrequencyUnit.Day, 1, null, false, Today, UserToday: Today))
            .IsSuccess.Should().BeTrue();
        await account.Database.SaveChangesAsync();
        account.Database.ChangeTracker.Clear();

        var result = await new GetHabitMetricsQueryHandler(account.Repository<Habit>(), account.Repository<User>(), account.Dates)
            .Handle(new(account.User.Id, habit.Id, Today.AddDays(-6), Today), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        (await account.Database.Habits.AsNoTracking().SingleAsync(row => row.Id == habit.Id)).IsBadHabit.Should().BeFalse();
        result.Value.Period!.CompletedHabits.Should().Be(0);
    }

    [Fact]
    public Task RescheduleSuggestion_ReadsNoNote() => SameForSmallAndLarge(async account =>
    {
        var late = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, account.User.Id, "Late", FrequencyUnit.Week, 1, Today.AddDays(-31))).Value;
        late.Log(Today.AddDays(-31), "Private note").IsSuccess.Should().BeTrue();
        late.Log(Today.AddDays(-24), "Private note").IsSuccess.Should().BeTrue();
        account.Database.Habits.Add(late);
        await account.Database.SaveChangesAsync();
        account.Database.ChangeTracker.Clear();
        account.Counter.Reset();
        var gate = Substitute.For<IPayGateService>();
        gate.CanUseSmartReschedule(account.User.Id, Arg.Any<CancellationToken>()).Returns(Result.Success());
        Habit? seen = null;
        var model = Substitute.For<IRescheduleSuggestionService>();
        model.GenerateAsync(Arg.Do<Habit>(habit => seen = habit), Today, "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new RescheduleSuggestion(FrequencyUnit.Day, 1, Today.AddDays(1), null, [], "Tomorrow")));
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var result = await new GetRescheduleSuggestionQueryHandler(account.Repository<Habit>(), account.Repository<HabitLog>(),
            account.Repository<User>(), gate, model, cache, account.Dates).Handle(new(account.User.Id, late.Id, "en"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        seen!.Logs.Select(log => log.Date).Should().BeEquivalentTo([Today.AddDays(-31), Today.AddDays(-24)]);
    });
}
