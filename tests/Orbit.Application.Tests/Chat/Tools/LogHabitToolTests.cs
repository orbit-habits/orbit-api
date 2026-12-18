using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Application.Tests.Chat.Tools;

public class LogHabitToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private IUserDateService _userDateService => _pipeline.UserDates;
    private readonly LogHabitTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 4, 3);

    public LogHabitToolTests()
    {
        _tool = new LogHabitTool(_pipeline.Mediator, _pipeline.HabitRepository, _userDateService);
        _userDateService.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Today);
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task SuccessfulLog_ReturnsSuccessAndCreatesLog()
    {
        var habit = CreateHabit("Water", FrequencyUnit.Day, 1);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Water");
        _pipeline.HabitLogs.Should().ContainSingle(log => log.HabitId == habit.Id && log.Date == Today && log.Value > 0);
    }

    [Fact]
    public async Task HabitNotFound_ReturnsError()
    {
        var id = Guid.NewGuid();

        var result = await Execute($$$"""{"habit_id": "{{{id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("not found");
    }

    [Fact]
    public async Task WrongUser_CannotLogAnothersHabit()
    {
        var habit = CreateHabit("Owner-only habit", FrequencyUnit.Day, 1);
        _pipeline.Habits.Add(habit);
        var attackerId = Guid.NewGuid();
        var attackerResult = await _tool.ExecuteAsync(ArgsFor(habit.Id), attackerId, CancellationToken.None);

        attackerResult.Success.Should().BeFalse();
        attackerResult.Error.Should().Be(ErrorMessages.HabitNotOwned.Message);
        _pipeline.HabitLogs.Should().BeEmpty();
        habit.Logs.Should().BeEmpty();
    }

    private static JsonElement ArgsFor(Guid habitId) =>
        JsonDocument.Parse($$"""{"habit_id":"{{habitId}}"}""").RootElement;

    [Fact]
    public async Task IgnoresUnknownNoteArgument_AndLogsSuccessfully()
    {
        var habit = CreateHabit("Exercise", FrequencyUnit.Day, 1);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}", "note": "30 min run"}""");

        result.Success.Should().BeTrue();
        _pipeline.HabitLogs.Should().ContainSingle(log => log.HabitId == habit.Id && log.Date == Today);
    }

    [Fact]
    public async Task AlreadyCompleted_ReturnsError()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Task", null, null, DueDate: Today)).Value;
        habit.Log(Today.AddDays(-1));
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(DomainErrors.CannotLogCompletedHabit.Message);
    }

    [Fact]
    public async Task FlexibleHabit_RejectsLogAfterWindowTarget()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible,
            UserId, "Flexible", FrequencyUnit.Week, 2, DueDate: Today)).Value;
        habit.Log(Today).IsSuccess.Should().BeTrue();
        _pipeline.Habits.Add(habit);

        var accepted = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");
        var rejected = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");

        accepted.Success.Should().BeTrue();
        rejected.Success.Should().BeFalse();
        rejected.Error.Should().Be("All instances for this period have already been completed or skipped.");
        habit.Logs.Count(log => log.Value > 0).Should().Be(2);
    }

    [Fact]
    public async Task FutureDate_ReturnsError()
    {
        var habit = CreateHabit("Water", FrequencyUnit.Day, 1);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}", "date": "2026-04-10"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.CannotLogFutureDate.Message);
    }

    [Fact]
    public async Task InvalidDateFormat_ReturnsError()
    {
        var habit = CreateHabit("Water", FrequencyUnit.Day, 1);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}", "date": "not-a-date"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Invalid date format");
    }

    [Fact]
    public async Task MissingHabitId_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id is required");
    }

    [Fact]
    public async Task PastDate_LogsSuccessfully()
    {
        var pastDate = new DateOnly(2026, 4, 1);
        var habit = CreateHabit("Read", FrequencyUnit.Day, 1, pastDate);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}", "date": "2026-04-01"}""");

        result.Success.Should().BeTrue();
        _pipeline.HabitLogs.Should().ContainSingle(log => log.HabitId == habit.Id && log.Date == pastDate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistedCompletion_FromDisposedContext_FailsWithoutDispatchOrNewRows(bool explicitPastDate)
    {
        var date = explicitPastDate ? Today.AddDays(-2) : Today;
        var options = new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var habit = CreateHabit("Water", FrequencyUnit.Day, 1);
        habit.Log(date).IsSuccess.Should().BeTrue();
        await using (var seed = new OrbitDbContext(options))
        {
            seed.Habits.Add(habit);
            await seed.SaveChangesAsync();
        }
        await using var context = new OrbitDbContext(options);
        var tool = new LogHabitTool(_pipeline.Mediator, new GenericRepository<Habit>(context), _userDateService);
        var args = explicitPastDate
            ? JsonSerializer.SerializeToElement(new { habit_id = habit.Id, date = date.ToString("yyyy-MM-dd") })
            : ArgsFor(habit.Id);

        var result = await tool.ExecuteAsync(args, UserId, default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("already");
        _pipeline.HabitLogs.Should().BeEmpty();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        (await context.SaveChangesAsync()).Should().Be(0);
        (await context.HabitLogs.IgnoreQueryFilters().ToListAsync()).Should().ContainSingle()
            .Which.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task SuccessfulLog_DisablesToggleForTheRequestedDate()
    {
        var date = Today.AddDays(-1);
        var habit = CreateHabit("Water", FrequencyUnit.Day, 1, date);
        var general = Habit.Create(new HabitCreateParams(HabitSchedule.General, UserId, "Pack bag", null, null, DueDate: Today)).Value;
        general.Log(Today.AddDays(-2)).IsSuccess.Should().BeTrue();
        _pipeline.Habits.AddRange([habit, general]);

        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            habit_id = habit.Id,
            date = date.ToString("yyyy-MM-dd")
        }), UserId, default);
        var repeat = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            habit_id = general.Id,
            date = date.ToString("yyyy-MM-dd")
        }), UserId, default);

        result.Success.Should().BeTrue();
        _pipeline.HabitLogs.Should().ContainSingle(log => log.HabitId == habit.Id && log.Date == date && !log.IsDeleted);
        repeat.Success.Should().BeFalse();
        general.IsCompleted.Should().BeTrue();
    }

    private Habit CreateHabit(string title, FrequencyUnit? freq, int? qty, DateOnly? dueDate = null) =>
        Habit.Create(new HabitCreateParams(freq is null ? HabitSchedule.OneTime : HabitSchedule.Recurring, UserId, title, freq, qty, DueDate: dueDate ?? Today)).Value;

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
