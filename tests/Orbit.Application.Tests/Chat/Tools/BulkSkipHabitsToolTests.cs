using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public class BulkSkipHabitsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private IGenericRepository<Habit> _habitRepo => _pipeline.HabitRepository;
    private IUserDateService _userDateService => _pipeline.UserDates;
    private readonly BulkSkipHabitsTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 4, 3);

    public BulkSkipHabitsToolTests()
    {
        _tool = new BulkSkipHabitsTool(_pipeline.Mediator, _habitRepo, _userDateService,
            new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(),
                _pipeline.UnitOfWork));
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
    }

    public void Dispose() => _pipeline.Dispose();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GeneralMembers_RealHandler_ExposesRejectionAndAccurateCounts(bool mixed, bool revised)
    {
        var general = Habit.Create(new HabitCreateParams(HabitSchedule.General, UserId, "Read", null, null, Today)).Value;
        var dated = CreateHabit("Daily", FrequencyUnit.Day, 1, Today);
        Habit[] habits = mixed ? [general, dated] : [general];
        SetupHabitLookup(habits);
        var before = (general.NextDueDate, general.UpdatedAtUtc);

        var arguments = revised
            ? JsonSerializer.Serialize(new { revised_items = habits.Select(habit => new { habit_id = habit.Id, date = Today.ToString("yyyy-MM-dd") }) })
            : JsonSerializer.Serialize(new { habit_ids = habits.Select(habit => habit.Id) });
        var result = await Execute(arguments);

        result.Success.Should().Be(mixed);
        if (!mixed)
            result.ErrorCode.Should().Be(DomainErrors.CannotSkipGeneralHabit.Code);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(mixed ? 1 : 0);
        payload.GetProperty("total_matched").GetInt32().Should().Be(habits.Length);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(1);
        var rejected = payload.GetProperty("results").EnumerateArray().Single(item => item.GetProperty("habit_id").GetGuid() == general.Id);
        rejected.GetProperty("error_code").GetString().Should().Be(DomainErrors.CannotSkipGeneralHabit.Code);
        (general.NextDueDate, general.UpdatedAtUtc).Should().Be(before);
        if (mixed)
            dated.NextDueDate.Should().BeAfter(Today);
        await _pipeline.UnitOfWork.Received(mixed ? 1 : 0).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SkipMultiple_ReturnsSkippedNames()
    {
        var h1 = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        var h2 = CreateHabit("Exercise", FrequencyUnit.Day, 1, Today);
        SetupHabitLookup(h1, h2);

        var result = await Execute($$$"""{"habit_ids": ["{{{h1.Id}}}", "{{{h2.Id}}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Skipped 2 of 2");
    }

    [Fact]
    public async Task SomeNotFound_SkipsFoundOnes()
    {
        var h1 = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        var missingId = Guid.NewGuid();
        SetupHabitLookup(h1);

        var result = await Execute($$$"""{"habit_ids": ["{{{h1.Id}}}", "{{{missingId}}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Skipped 1 of 1");
    }

    [Fact]
    public async Task AllNotFound_ReturnsError()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>()
        ).Returns(new List<Habit>());

        var result = await Execute($$$"""{"habit_ids": ["{{{id1}}}", "{{{id2}}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("No matching habits");
    }

    [Fact]
    public async Task CompletedHabits_SkipsCompleted()
    {
        var completed = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Task", null, null, DueDate: Today)).Value;
        completed.Log(Today);
        var active = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        SetupHabitLookup(completed, active);

        var result = await Execute($$$"""{"revised_items": [{"habit_id": "{{{completed.Id}}}", "date": "2026-04-03"}, {"habit_id": "{{{active.Id}}}", "date": "2026-04-03"}]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Skipped 1 of 2");
        result.EntityName.Should().Contain("Partial result");
    }

    [Fact]
    public async Task EmptyIdList_ReturnsError()
    {
        var result = await Execute("""{"habit_ids": []}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_ids");
    }

    [Fact]
    public async Task MissingHabitIds_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("filter or habit_ids");
    }

    [Fact]
    public async Task ConflictingSelectors_ReturnsErrorBeforeLoadingTargets()
    {
        var habitId = Guid.NewGuid();

        var result = await Execute($$$"""{"habit_ids":["{{{habitId}}}"],"filter":{"all":true}}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("cannot combine");
        await _habitRepo.DidNotReceiveWithAnyArgs().FindAsync(default!, default!, default);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OneTimeTask_DefaultsCommandDateToToday()
    {
        var task = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Buy milk", null, null, DueDate: Today)).Value;
        SetupHabitLookup(task);

        var result = await Execute($$$"""{"habit_ids": ["{{{task.Id}}}"]}""");

        result.Success.Should().BeTrue();
        task.NextDueDate.Should().Be(Today.AddDays(1));
    }

    [Fact]
    public async Task DifferentUserHabit_IsNotSkipped()
    {
        var otherUserId = Guid.NewGuid();
        var otherUserHabit = Habit.Create(
            new HabitCreateParams(HabitSchedule.Recurring, otherUserId, "Other user habit", FrequencyUnit.Day, 1, DueDate: Today)).Value;
        SetupHabitLookup(otherUserHabit);

        var result = await Execute($$$"""{"habit_ids": ["{{{otherUserHabit.Id}}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("No matching habits");
    }

    [Fact]
    public async Task AllFilter_SkipsEveryMatchAcrossBoundedCommands()
    {
        var habits = Enumerable.Range(1, 205)
            .Select(index => CreateHabit($"Habit {index}", FrequencyUnit.Day, 1, Today))
            .ToArray();
        SetupHabitLookup(habits);

        var result = await Execute("""{"filter":{"all":true}}""");

        result.EntityName.Should().Contain("Skipped 205 of 205");
        habits.Should().OnlyContain(habit => habit.NextDueDate == Today.AddDays(1));
        await _pipeline.UnitOfWork.Received(3).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ToDate_SendsEachHabitToThatDayOnceAndKeepsItsPattern()
    {
        var monday = new DateOnly(2026, 4, 6);
        var task = CreateHabit("Call bank", null, null, Today);
        var daily = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        var friday = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Review", FrequencyUnit.Day, 1,
            Today, Days: [DayOfWeek.Friday])).Value;
        SetupHabitLookup(task, daily, friday);

        var result = await Execute($$$"""{"habit_ids": ["{{{task.Id}}}", "{{{daily.Id}}}", "{{{friday.Id}}}"], "to_date": "2026-04-06"}""");

        result.Success.Should().BeTrue(result.Error);
        task.NextDueDate.Should().Be(monday);
        daily.NextDueDate.Should().Be(monday);
        friday.MovedOccurrenceDate.Should().Be(monday);
        friday.NextDueDate.Should().Be(new DateOnly(2026, 4, 10));
    }

    [Fact]
    public async Task ToDateOfToday_FailsWithTheNotFutureCode()
    {
        var daily = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        SetupHabitLookup(daily);

        var json = $$$"""{"habit_ids": ["{{{daily.Id}}}"], "to_date": "2026-04-03"}""";

        var check = await _tool.CheckArgumentsAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
        var result = await Execute(json);

        check.ErrorCode.Should().Be(DomainErrors.MoveDateNotFuture.Code);
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("applied_count").GetInt32().Should().Be(0);
        daily.NextDueDate.Should().Be(Today);
    }

    [Theory]
    [InlineData("move_to_today")]
    [InlineData("completed_task")]
    [InlineData("future_date")]
    public async Task EveryItemFailsWithAnyCode_ToolFailsWithThatCodeAndReason(string scenario)
    {
        var habit = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        if (scenario == "completed_task")
        {
            habit = CreateHabit("Call bank", null, null, Today);
            habit.Log(Today);
        }
        SetupHabitLookup(habit);
        var (json, expected) = scenario switch
        {
            "move_to_today" => ($$$"""{"habit_ids": ["{{{habit.Id}}}"], "to_date": "2026-04-03"}""", DomainErrors.MoveDateNotFuture),
            "completed_task" => ($$$"""{"revised_items": [{"habit_id": "{{{habit.Id}}}", "date": "2026-04-03"}]}""", ErrorMessages.CannotSkipCompletedHabit),
            _ => ($$$"""{"revised_items": [{"habit_id": "{{{habit.Id}}}", "date": "2026-04-05"}]}""", ErrorMessages.CannotSkipFutureDate)
        };

        var result = await Execute(json);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(expected.Code);
        result.Error.Should().Be(expected.Message);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(0);
        payload.GetProperty("results").EnumerateArray().Single().GetProperty("error_code").GetString().Should().Be(expected.Code);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SomeItemsFail_StaysSuccessfulAndNamesEachFailedItemReason()
    {
        var done = CreateHabit("Call bank", null, null, Today);
        done.Log(Today);
        var daily = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        SetupHabitLookup(done, daily);

        var result = await Execute($$$"""{"revised_items": [{"habit_id": "{{{done.Id}}}", "date": "2026-04-03"}, {"habit_id": "{{{daily.Id}}}", "date": "2026-04-03"}]}""");

        result.Success.Should().BeTrue(result.Error);
        result.ErrorCode.Should().BeNull();
        var failed = JsonSerializer.SerializeToElement(result.Payload).GetProperty("results").EnumerateArray()
            .Single(item => item.GetProperty("habit_id").GetGuid() == done.Id);
        failed.GetProperty("error_code").GetString().Should().Be(ErrorMessages.CannotSkipCompletedHabit.Code);
        failed.GetProperty("error").GetString().Should().Be(ErrorMessages.CannotSkipCompletedHabit.Message);
        daily.NextDueDate.Should().Be(Today.AddDays(1));
    }

    [Fact]
    public async Task ToDateThatIsNotADay_IsRefused()
    {
        var daily = CreateHabit("Water", FrequencyUnit.Day, 1, Today);
        SetupHabitLookup(daily);

        var result = await Execute($$$"""{"habit_ids": ["{{{daily.Id}}}"], "to_date": "monday"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("to_date");
        daily.NextDueDate.Should().Be(Today);
    }

    [Fact]
    public void Schema_OffersAnOptionalToDateThatSendsTheHabitsToOneDayOnce()
    {
        var schema = JsonSerializer.SerializeToElement(_tool.GetParameterSchema());
        var toDate = schema.GetProperty("properties").GetProperty("to_date");

        _tool.Description.Should().Contain("to_date sends them to one day once, pattern kept");
        toDate.GetProperty("type").EnumerateArray().Select(type => type.GetString()).Should().Contain("null");
    }

    private Habit CreateHabit(string title, FrequencyUnit? freq, int? qty, DateOnly dueDate)
    {
        return Habit.Create(new HabitCreateParams(((FrequencyUnit?)(freq)) is null ? HabitSchedule.OneTime : HabitSchedule.Recurring, UserId, title, freq, qty, DueDate: dueDate)).Value;
    }

    private void SetupHabitLookup(params Habit[] habits)
    {
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>()
        ).Returns(callInfo =>
        {
            var predicate = callInfo.ArgAt<Expression<Func<Habit, bool>>>(0).Compile();
            return habits.Where(predicate).ToList();
        });
        _pipeline.Habits.AddRange(habits);
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
