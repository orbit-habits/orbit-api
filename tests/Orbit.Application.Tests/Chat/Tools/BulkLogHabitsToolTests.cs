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

public class BulkLogHabitsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private IGenericRepository<Habit> _habitRepo => _pipeline.HabitRepository;
    private IUserDateService _userDateService => _pipeline.UserDates;
    private readonly BulkLogHabitsTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 4, 3);

    public BulkLogHabitsToolTests()
    {
        _tool = new BulkLogHabitsTool(_pipeline.Mediator, _habitRepo, _userDateService,
            new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(),
                _pipeline.UnitOfWork));
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
    }

    public void Dispose() => _pipeline.Dispose();

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(BulkLogHabitsTool), "", MemberType = typeof(OptionalParameterCases))]
    public async Task OptionalNull_LogsSameHabitsAndDatesAsAbsent(string field)
    {
        var habit = CreateHabit("Read");
        SetupHabitsFound(habit);
        var body = field == "habit_ids" ? new Dictionary<string, object?> { ["filter"] = new { all = true } } : new Dictionary<string, object?> { ["habit_ids"] = new[] { habit.Id } };
        (await Execute(JsonSerializer.Serialize(body))).Success.Should().BeTrue();
        var second = CreateHabit("Read");
        _pipeline.Habits.Clear();
        SetupHabitsFound(second);
        if (field != "habit_ids") body["habit_ids"] = new[] { second.Id };
        body[field] = null;
        (await Execute(JsonSerializer.Serialize(body))).Success.Should().BeTrue();
        _pipeline.HabitLogs.Select(log => log.Date).Should().Equal(Today, Today);
    }

    [Fact]
    public async Task LogMultiple_ReturnsHonestCounts()
    {
        var h1 = CreateHabit("Water");
        var h2 = CreateHabit("Exercise");
        SetupHabitsFound(h1, h2);

        var result = await Execute($$$"""{"habit_ids": ["{{{h1.Id}}}", "{{{h2.Id}}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Logged 2 of 2");
        result.EntityName.Should().Contain("Complete result");
        _pipeline.HabitLogs.Select(log => log.HabitId).Should().BeEquivalentTo([h1.Id, h2.Id]);
    }

    [Fact]
    public async Task SomeNotFound_LogsFoundOnes()
    {
        var h1 = CreateHabit("Water");
        var missingId = Guid.NewGuid();
        SetupHabitsFound(h1);
        var result = await Execute($$$"""{"habit_ids": ["{{{h1.Id}}}", "{{{missingId}}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Logged 1 of 1");
    }

    [Fact]
    public async Task AllNotFound_ReturnsError()
    {
        SetupHabitsFound();
        var id1 = Guid.NewGuid();
        var result = await Execute($$$"""{"habit_ids": ["{{{id1}}}"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("No matching habits");
    }

    [Fact]
    public async Task AlreadyLogged_CountsTheHabitAsUnchangedAndKeepsTheResultComplete()
    {
        var logged = CreateHabit("Water");
        logged.Log(Today);
        var fresh = CreateHabit("Exercise");
        SetupHabitsFound(logged, fresh);

        var result = await Execute($$$"""{"habit_ids": ["{{{logged.Id}}}", "{{{fresh.Id}}}"]}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Contain("Logged 1 of 2");
        result.EntityName.Should().Contain("1 already in that state");
        result.EntityName.Should().Contain("Complete result");
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(1);
        payload.GetProperty("unchanged_count").GetInt32().Should().Be(1);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(0);
        payload.GetProperty("partial").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task AlreadyLoggedNextToAFailedItem_StillReportsAPartialResult()
    {
        var logged = CreateHabit("Water");
        logged.Log(Today);
        var failed = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Exercise", FrequencyUnit.Day, 1, DueDate: Today.AddDays(5))).Value;
        SetupHabitsFound(logged, failed);

        var result = await Execute($$$"""{"habit_ids": ["{{{logged.Id}}}", "{{{failed.Id}}}"]}""");

        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(0);
        payload.GetProperty("unchanged_count").GetInt32().Should().Be(1);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(1);
        payload.GetProperty("partial").GetBoolean().Should().BeTrue();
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
    public async Task IgnoresUnknownNoteArgument_AndLogsSuccessfully()
    {
        var h1 = CreateHabit("Water");
        SetupHabitsFound(h1);

        var result = await Execute($$$"""{"habit_ids": ["{{{h1.Id}}}"], "note": "Morning routine"}""");

        result.Success.Should().BeTrue();
        _pipeline.HabitLogs.Should().ContainSingle(log => log.HabitId == h1.Id && log.Date == Today);
    }

    [Fact]
    public async Task WrongUser_CannotLogAnothersHabit()
    {
        var habit = CreateHabit("Owner-only habit");
        SetupHabitsFound(habit);
        var attackerId = Guid.NewGuid();
        var attackerResult = await _tool.ExecuteAsync(ArgsFor(habit.Id), attackerId, CancellationToken.None);

        attackerResult.Success.Should().BeFalse();
        attackerResult.Error.Should().Contain("No matching habits");
        _pipeline.HabitLogs.Should().BeEmpty();
    }

    [Fact]
    public async Task AllFilter_LogsEveryMatchAcrossBoundedCommands()
    {
        var habits = Enumerable.Range(1, 205).Select(index => CreateHabit($"Habit {index}")).ToArray();
        SetupHabitsFound(habits);

        var result = await Execute("""{"filter":{"all":true}}""");

        result.EntityName.Should().Contain("Logged 205 of 205");
        _pipeline.HabitLogs.Should().HaveCount(205);
        await _pipeline.Streaks.Received(3).RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LaterChunkFailure_ReportsOnlyCommittedMatchesAsPartial()
    {
        var habits = Enumerable.Range(1, 205).Select(index => CreateHabit($"Habit {index}")).ToArray();
        var commandCount = 0;
        SetupHabitsFound(habits);
        _pipeline.Streaks.RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(_ => ++commandCount == 2 ? Task.FromException<Orbit.Domain.Models.UserStreakState?>(new InvalidOperationException("write failed")) : Task.FromResult<Orbit.Domain.Models.UserStreakState?>(null));

        var result = await Execute("""{"filter":{"all":true}}""");

        result.EntityName.Should().Contain("Logged 100 of 205");
        result.EntityName.Should().Contain("Partial result");
        commandCount.Should().Be(2);
    }

    [Fact]
    public async Task LaterChunkException_ReportsExactCommittedCountsAsPartial()
    {
        var habits = Enumerable.Range(1, 205).Select(index => CreateHabit($"Habit {index}")).ToArray();
        var commandCount = 0;
        SetupHabitsFound(habits);
        _pipeline.Streaks.RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>())
            .Returns(_ => ++commandCount == 2 ? Task.FromException<Orbit.Domain.Models.UserStreakState?>(new InvalidOperationException("write failed")) : Task.FromResult<Orbit.Domain.Models.UserStreakState?>(null));

        var result = await Execute("""{"filter":{"all":true}}""");

        result.Success.Should().BeTrue();
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(100);
        payload.GetProperty("total_matched").GetInt32().Should().Be(205);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(105);
        payload.GetProperty("partial").GetBoolean().Should().BeTrue();
        result.EntityName.Should().Contain("Partial result");
        commandCount.Should().Be(2);
    }

    private static JsonElement ArgsFor(Guid habitId) =>
        JsonDocument.Parse($$"""{"habit_ids":["{{habitId}}"]}""").RootElement;

    private Habit CreateHabit(string title)
    {
        return Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, DueDate: Today)).Value;
    }

    private void SetupHabitsFound(params Habit[] habits)
    {
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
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
