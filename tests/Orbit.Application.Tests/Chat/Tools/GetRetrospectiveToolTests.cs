using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat.Tools;

public class GetRetrospectiveToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private IUserDateService _userDateService => _pipeline.UserDates;
    private readonly GetRetrospectiveTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 6, 4);

    public GetRetrospectiveToolTests()
    {
        _tool = new GetRetrospectiveTool(_pipeline.Mediator, _userDateService);
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>()).Returns(1);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Read", FrequencyUnit.Day, 1, Today)).Value;
        habit.Log(Today);
        _pipeline.Habits.Add(habit);
        _pipeline.Retrospectives.GenerateRetrospectiveAsync(Arg.Any<List<Habit>>(), Arg.Any<DateOnly>(),
            Arg.Any<DateOnly>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>(), Arg.Any<int>())
            .Returns(Result.Success(new RetrospectiveNarrative("Last week you kept a 5-day streak.", "", "", "")));
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public async Task Success_ReturnsPayload()
    {
        var result = await Execute("{}");

        result.Success.Should().BeTrue();
        result.Payload.Should().BeOfType<RetrospectiveResponse>()
            .Which.Narrative.Highlights.Should().Be("Last week you kept a 5-day streak.");
    }

    [Fact]
    public async Task PayGateFailure_PropagatesError()
    {
        _pipeline.User.StartTrial(DateTime.UtcNow.AddDays(-1));

        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.ProFeature.Message);
    }

    [Fact]
    public async Task MonthPeriod_DerivesThirtyDayRange()
    {
        var response = (await Execute("""{"period": "month"}""")).Payload.Should().BeOfType<RetrospectiveResponse>().Subject;

        response.Period.Should().Be("month");
        (response.DateTo!.Value.DayNumber - response.DateFrom!.Value.DayNumber + 1).Should().Be(30);
        response.DateTo.Should().Be(Today);
    }

    [Fact]
    public async Task NoPeriod_DefaultsToWeek_AnchoredOnMondayStart()
    {
        var response = (await Execute("{}")).Payload.Should().BeOfType<RetrospectiveResponse>().Subject;

        response.Period.Should().Be("week");
        response.DateFrom.Should().Be(new DateOnly(2026, 6, 1));
        response.DateTo.Should().Be(Today);
    }

    [Fact]
    public async Task WeekPeriod_SundayStartUser_AnchorsOnSunday()
    {
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>()).Returns(0);

        var response = (await Execute("""{"period": "week"}""")).Payload.Should().BeOfType<RetrospectiveResponse>().Subject;

        response.Period.Should().Be("week");
        response.DateFrom.Should().Be(new DateOnly(2026, 5, 31));
        response.DateTo.Should().Be(Today);
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
