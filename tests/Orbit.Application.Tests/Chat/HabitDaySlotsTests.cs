using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class HabitDaySlotsTests
{
    private static readonly DateOnly Today = new(2026, 4, 3);
    private static readonly Guid UserId = Guid.NewGuid();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static Habit Count(int quantity, int logged = 0)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, UserId, "Read", FrequencyUnit.Week, quantity, Today)).Value;
        for (var index = 0; index < logged; index++)
            habit.Log(Today.AddDays(-index)).IsSuccess.Should().BeTrue();
        return habit;
    }

    private static Task<IReadOnlyList<HabitDayClash>> ClashesAsync(IReadOnlyList<HabitDaySlot> held, IReadOnlyList<HabitDaySlot> incoming, params Habit[] habits) =>
        HabitDaySlots.ClashesAsync(held, incoming, ids => Task.FromResult<IReadOnlyList<Habit>>([.. habits.Where(habit => ids.Contains(habit.Id))]),
            () => Task.FromResult(1));

    [Fact]
    public void Read_TakesTheHabitsOfThePreviewAndTheDateOfTheArguments()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        HabitDaySlots.Read("bulk_skip_habits", Json(new { filter = new { search = "x" }, date = "2026-04-01" }), [first, second], Today)
            .Should().Equal(new HabitDaySlot(first, new DateOnly(2026, 4, 1), HabitDayKind.Skip), new HabitDaySlot(second, new DateOnly(2026, 4, 1), HabitDayKind.Skip));
    }

    [Fact]
    public void Read_UsesTodayWhenNoDateIsNamedAndEachDateOfDates()
    {
        var id = Guid.NewGuid();

        HabitDaySlots.Read("log_habit", Json(new { habit_id = id }), [], Today).Should().Equal(new HabitDaySlot(id, Today, HabitDayKind.Log));
        HabitDaySlots.Read("bulk_log_habits", Json(new { habit_ids = new[] { id }, dates = new[] { "2026-04-01", "2026-04-02" } }), [], Today)
            .Select(slot => slot.Date).Should().Equal(new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 2));
    }

    [Fact]
    public void Read_KeepsTheDateOfEachItemAndReadsUnlogItemsWithNoDate()
    {
        var id = Guid.NewGuid();

        HabitDaySlots.Read("bulk_log_habits", Json(new { revised_items = new[] { new { habit_id = id, date = "2026-04-01" } } }), [], Today)
            .Should().Equal(new HabitDaySlot(id, new DateOnly(2026, 4, 1), HabitDayKind.Log));
        HabitDaySlots.Read("unlog_habit", Json(new { items = new[] { new { habit_id = id } } }), [id], Today)
            .Should().Equal(new HabitDaySlot(id, Today, HabitDayKind.Unlog));
    }

    [Fact]
    public void Read_ReturnsNothingForAToolThatActsOnNoDay()
    {
        HabitDaySlots.Read("update_habit", Json(new { habit_id = Guid.NewGuid() }), [], Today).Should().BeEmpty();
    }

    [Fact]
    public void ReadHeld_SplitsAChangeSetByTheIndexPrefixOfItsItems()
    {
        var logged = Guid.NewGuid();
        var skipped = Guid.NewGuid();
        var arguments = Json(new
        {
            operations = new object[]
            {
                new { PendingOperationId = Guid.NewGuid(), OperationId = "bulk_log_habits", Arguments = new { filter = new { search = "a" } }, PreviewFingerprint = "a" },
                new { PendingOperationId = Guid.NewGuid(), OperationId = "bulk_skip_habits", Arguments = new { filter = new { search = "b" } }, PreviewFingerprint = "b" }
            }
        });
        PendingOperationItem Item(string id, Guid habit) => new(id, habit, "x", [], "state");

        HabitDaySlots.ReadHeld(AccountChangeSet.OperationName, arguments, [Item("0/a", logged), Item("1/b", skipped)], Today)
            .Should().Equal(new HabitDaySlot(logged, Today, HabitDayKind.Log), new HabitDaySlot(skipped, Today, HabitDayKind.Skip));
    }

    [Fact]
    public async Task Clashes_NamesADifferentKindOnTheSameHabitAndDateOnly()
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var log = new HabitDaySlot(id, Today, HabitDayKind.Log);

        (await ClashesAsync([log], [new(id, Today, HabitDayKind.Log)])).Should().BeEmpty("one kind is one entry");
        (await ClashesAsync([log], [new(id, Today.AddDays(-1), HabitDayKind.Skip), new(other, Today, HabitDayKind.Skip)])).Should().BeEmpty();
        (await ClashesAsync([log], [new(id, Today, HabitDayKind.Unlog)])).Should().Equal(new HabitDayClash(id, Today));
    }

    [Theory]
    [InlineData(3, 0, HabitDayKind.Log, HabitDayKind.Skip, 0)]
    [InlineData(3, 1, HabitDayKind.Unlog, HabitDayKind.Skip, 0)]
    [InlineData(2, 0, HabitDayKind.Skip, HabitDayKind.Log, 0)]
    [InlineData(1, 0, HabitDayKind.Log, HabitDayKind.Skip, 1)]
    [InlineData(1, 1, HabitDayKind.Unlog, HabitDayKind.Skip, 1)]
    [InlineData(3, 0, HabitDayKind.Log, HabitDayKind.Unlog, 1)]
    public async Task Clashes_LetACountHabitHoldASkipBesideALogOrAnUndoWhenTheRemainingCountCoversEachWriteThatAddsAnInstance(
        int quantity, int logged, HabitDayKind first, HabitDayKind second, int clashes)
    {
        var habit = Count(quantity, logged);

        (await ClashesAsync([new(habit.Id, Today, first)], [new(habit.Id, Today, second)], habit)).Should().HaveCount(clashes);
    }

    [Fact]
    public async Task Clashes_CountEachWriteThatAddsAnInstanceInThePeriodNotOnlyThoseOfTheDay()
    {
        var habit = Count(2);
        HabitDaySlot[] held = [new(habit.Id, Today, HabitDayKind.Log), new(habit.Id, Today.AddDays(-1), HabitDayKind.Log)];

        (await ClashesAsync(held, [new(habit.Id, Today, HabitDayKind.Skip)], habit)).Should().HaveCount(1, "three writes need three instances");
    }

    [Fact]
    public async Task Clashes_RefuseThreeKindsOnOneDayAndAnyPairOfAHabitThatIsNotACountHabit()
    {
        var habit = Count(5);
        var daily = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Run", FrequencyUnit.Day, 1, Today)).Value;

        (await ClashesAsync([new(habit.Id, Today, HabitDayKind.Log), new(habit.Id, Today, HabitDayKind.Skip)],
            [new(habit.Id, Today, HabitDayKind.Unlog)], habit)).Should().HaveCount(1);
        (await ClashesAsync([new(daily.Id, Today, HabitDayKind.Log)], [new(daily.Id, Today, HabitDayKind.Skip)], daily)).Should().HaveCount(1);
    }

    [Fact]
    public async Task Clashes_ReadTheHabitsOnlyWhenASkipMeetsAnotherWrite()
    {
        var id = Guid.NewGuid();
        var reads = 0;

        async Task<IReadOnlyList<HabitDayClash>> Run(HabitDayKind first, HabitDayKind second) => await HabitDaySlots.ClashesAsync(
            [new(id, Today, first)], [new(id, Today, second)], _ => { reads++; return Task.FromResult<IReadOnlyList<Habit>>([]); }, () => Task.FromResult(1));

        await Run(HabitDayKind.Log, HabitDayKind.Unlog);
        reads.Should().Be(0);
        (await Run(HabitDayKind.Log, HabitDayKind.Skip)).Should().HaveCount(1, "a habit that is not a count habit holds no pair");
        reads.Should().Be(1);
    }

    [Fact]
    public void Refusal_NamesTheHabitAndTheDate()
    {
        var id = Guid.NewGuid();

        var error = HabitDaySlots.Refusal("call", [new(id, Today)], _ => "Stretch");

        error.Code.Should().Be(ChangeListCompiler.RecordInTwoChanges);
        error.Message.Should().Contain("Stretch on 2026-04-03");
        error.Records.Should().ContainSingle().Which.Id.Should().Be(id.ToString());
    }
}
