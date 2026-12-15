using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Chat.Tools;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class GetHabitMonthToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();

    public void Dispose() => _pipeline.Dispose();

    [Theory]
    [InlineData("{\"date_from\":\"next month\"}")]
    [InlineData("{\"date_to\":17}")]
    [InlineData("[]")]
    public async Task InvalidDateArgumentsFailWithoutDispatchingARead(string json)
    {
        var result = await new GetHabitMonthTool(_pipeline.Mediator).ExecuteAsync(JsonDocument.Parse(json).RootElement,
            Guid.NewGuid(), default);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("HABIT_CALENDAR_RANGE_INVALID");
        _pipeline.UserDates.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task OmittedArgumentsDeferLocalMonthResolutionToQuery()
    {
        var user = _pipeline.User.Id;
        var result = await new GetHabitMonthTool(_pipeline.Mediator).ExecuteAsync(JsonDocument.Parse("{\"window\":\"month\"}").RootElement, user, default);
        result.Success.Should().BeTrue();
        var card = result.Payload.Should().BeOfType<HabitMonthCard>().Subject;
        card.DateFrom.Should().Be(new DateOnly(2026, 5, 1));
        card.DateTo.Should().Be(new DateOnly(2026, 5, 31));
        card.Language.Should().Be("en");
        await _pipeline.UserDates.Received().GetUserTodayAsync(user, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"relative_period\":\"today\"}")]
    [InlineData("{\"window\":\"month\",\"relative_period\":\"today\"}")]
    public async Task DayRequestsDoNotFitTheCalendarWindowSchema(string json)
    {
        var tool = new GetHabitMonthTool(_pipeline.Mediator);
        var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());
        schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Should().Contain("window");
        var result = await tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, Guid.NewGuid(), default);
        result.ErrorCode.Should().Be("HABIT_CALENDAR_RANGE_INVALID");
        _pipeline.UserDates.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"window\":\"month\",\"relative_period\":\"this_month\"}")]
    [InlineData("{\"window\":\"date_range\",\"date_from\":\"2026-10-01\",\"date_to\":\"2026-10-31\"}")]
    public void ExplicitCalendarWindowsFitTheSchema(string json) =>
        ChatToolArgumentCheck.HasValidShape(new GetHabitMonthTool(_pipeline.Mediator),
            JsonDocument.Parse(json).RootElement).Should().BeTrue();

    [Theory]
    [InlineData("{\"window\":\"date_range\"}")]
    [InlineData("{\"window\":\"date_range\",\"date_from\":\"2026-10-31\",\"date_to\":\"2026-10-31\"}")]
    public async Task CalendarRangeRequiresMoreThanOneDay(string json)
    {
        var result = await new GetHabitMonthTool(_pipeline.Mediator).ExecuteAsync(JsonDocument.Parse(json).RootElement, Guid.NewGuid(), default);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("HABIT_CALENDAR_RANGE_INVALID");
        _pipeline.UserDates.ReceivedCalls().Should().BeEmpty();
    }
}
