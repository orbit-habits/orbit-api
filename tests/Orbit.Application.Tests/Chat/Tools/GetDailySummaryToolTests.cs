using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public class GetDailySummaryToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly GetDailySummaryTool _tool;

    private Guid UserId => _pipeline.User.Id;
    private static readonly DateOnly Today = new(2026, 6, 4);

    public GetDailySummaryToolTests()
    {
        _tool = new GetDailySummaryTool(_pipeline.Mediator, _pipeline.UserDates);
        _pipeline.UserDates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Description_OffersTheNarrativeForTodaysNextPendingStep()
    {
        _tool.Description.Should().Contain("today's next pending step")
            .And.Contain("For what to do next today, pass relative_period: today and generate_narrative: true")
            .And.NotContain("Use only when");
        var schema = JsonSerializer.SerializeToElement(_tool.GetParameterSchema());
        schema.GetProperty("properties").GetProperty("generate_narrative").GetProperty("description")
            .GetString().Should().Contain("true for a next-step recommendation today");
    }

    [Fact]
    public async Task Success_ReturnsPayload()
    {
        _pipeline.Summaries.GenerateSummaryAsync(Arg.Any<IEnumerable<Habit>>(),
            Arg.Is<DailySummaryContext>(c => c.UserId == UserId && c.DateFrom == Today && c.DateTo == Today && c.Language == "en"),
            Arg.Any<CancellationToken>())
            .Returns(Result.Success(new DailySummaryContent("You completed 3 of 4 habits today.", "")));

        var result = await Execute("""{"generate_narrative":true}""");

        result.Success.Should().BeTrue();
        result.Payload.Should().BeOfType<DailySummaryResponse>().Which.Summary.Should().Be("You completed 3 of 4 habits today.");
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
    public async Task NoDates_DefaultsBothToUserToday()
    {
        var result = await Execute("{}");

        var payload = result.Payload.Should().BeOfType<DailySummaryResponse>().Subject;
        payload.Summary.Should().BeEmpty();
        payload.ReadCard!.Date.Should().Be(Today);
        await _pipeline.Summaries.DidNotReceiveWithAnyArgs().GenerateSummaryAsync(default!, default!, default);
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
