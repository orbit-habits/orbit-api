using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat.Tools;

public class GetHabitMetricsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly GetHabitMetricsTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly Guid HabitId = Guid.NewGuid();

    public GetHabitMetricsToolTests() => _tool = new GetHabitMetricsTool(_pipeline.Mediator);

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task Success_ReturnsPayload()
    {
        var today = new DateOnly(2026, 6, 3);
        _pipeline.UserDates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(today);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Read", FrequencyUnit.Day, 1, DueDate: today)).Value;
        habit.Log(today);
        _pipeline.Habits.Add(habit);

        var result = await Execute($$$"""{"habit_id": "{{{habit.Id}}}"}""");

        result.Success.Should().BeTrue();
        var payload = result.Payload.Should().BeOfType<HabitMetrics>().Subject;
        payload.HabitId.Should().Be(habit.Id);
        payload.TotalCompletions.Should().Be(1);
        payload.LastCompletedDate.Should().Be(today);
    }

    [Fact]
    public async Task InvalidGuid_ReturnsErrorWithoutSendingQuery()
    {
        var result = await Execute("""{"habit_id": "not-a-guid"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habit_id must be a valid GUID");
        _pipeline.HabitRepository.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task HabitNotFound_PropagatesError()
    {
        var result = await Execute($$$"""{"habit_id": "{{{HabitId}}}"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
