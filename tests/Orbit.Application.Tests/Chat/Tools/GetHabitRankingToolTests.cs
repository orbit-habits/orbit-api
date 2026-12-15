using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class GetHabitRankingToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();

    public void Dispose() => _pipeline.Dispose();

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"window\":\"rolling_months\",\"months\":0}")]
    [InlineData("{\"date_from\":\"2026-10-20\",\"date_to_exclusive\":\"2026-10-19\"}")]
    [InlineData("{\"query_token\":\"bound\",\"refresh\":true,\"months\":6}")]
    public async Task InvalidQuery_ReturnsToolFailureInsteadOfThrowingFromValidationPipeline(string json)
    {
        var result = await new GetHabitRankingTool(_pipeline.Mediator).ExecuteAsync(
            JsonDocument.Parse(json).RootElement, Guid.NewGuid(), default);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("HABIT_RANKING_INVALID");
        _pipeline.HabitRankings.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"months\":\"6\"}")]
    [InlineData("{\"date_from\":\"not-a-date\"}")]
    [InlineData("{\"habit_ids\":[\"not-a-guid\"]}")]
    public async Task MalformedArguments_ReturnFailureBeforeDispatch(string json)
    {
        var result = await new GetHabitRankingTool(_pipeline.Mediator).ExecuteAsync(JsonDocument.Parse(json).RootElement, Guid.NewGuid(), default);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("HABIT_RANKING_INVALID");
        _pipeline.HabitRankings.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("rolling_months", "2025-11-01", "2026-05-02")]
    [InlineData("complete_months", "2025-11-01", "2026-05-01")]
    public async Task CalendarWindow_AndNullableOptionalFields_ReachTheDeterministicQuery(string window, string from, string toExclusive)
    {
        var user = _pipeline.User.Id;
        _pipeline.HabitRankings.ReadAsync(Arg.Any<HabitRankingDefinition>(), 0, Arg.Any<CancellationToken>())
            .Returns(new HabitRankingPage([], 0, 0, "fp"));
        var args = JsonSerializer.SerializeToElement(new
        {
            window,
            months = 6,
            date_from = (string?)null,
            date_to_exclusive = (string?)null,
            metric = (string?)null,
            habit_ids = (string[]?)null,
            page_size = (int?)null,
            query_token = (string?)null,
            cursor = (string?)null,
            refresh = (bool?)null
        });
        var tool = new GetHabitRankingTool(_pipeline.Mediator);

        var result = await tool.ExecuteAsync(args, user, default);

        tool.IsReadOnly.Should().BeTrue();
        result.Success.Should().BeTrue();
        var response = result.Payload.Should().BeOfType<HabitRankingResponse>().Subject;
        response.Query.DateFrom.Should().Be(DateOnly.Parse(from, CultureInfo.InvariantCulture));
        response.Query.DateToExclusive.Should().Be(DateOnly.Parse(toExclusive, CultureInfo.InvariantCulture));
        response.Query.HabitIds.Should().BeEmpty();
        await _pipeline.UserDates.Received(1).GetUserTodayAsync(user, Arg.Any<CancellationToken>());
    }
}
