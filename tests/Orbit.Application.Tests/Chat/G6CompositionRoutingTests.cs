using Orbit.Infrastructure.Services;
using Orbit.Domain.Interfaces;
using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Calendar.Queries;
using Orbit.Application.Common;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.FeatureExplanations;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData(50, "partial", 50)]
    [InlineData(100, "complete", 51)]
    public async Task G6_PartialFixtureKeepsTruthfulPagination(int limit, string completeness, int count)
    {
        SetupUserAndPayGate();
        EnableComposition();
        var habits = Enumerable.Range(0, 51).Select(index => CreateHabit("Habit " + index)).ToArray();
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>()).Returns(habits);
        var tool = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var handler = CreateHandler(tool);
        UseProductionReadExecutor(tool);
        SetupAiResponse(HonestyReplay(limit == 100 ? "g6rerun-composition-partial-en-r1" : "g6rerun-composition-partial-en-r3"));

        var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema()).GetProperty("properties").GetProperty("limit");
        schema.GetProperty("description").GetString().Should().Contain("Use 50 unless").And.Contain("all habits");

        var result = await handler.Handle(new(UserId, "Show all my habits, including whether the list is incomplete.",
            ClientContext: new(SupportsParts: true, PartKinds: ["habitList"], SupportsHabitListCard: true)), default);

        var card = result.Value.Parts.Should().ContainSingle().Which.Should().BeOfType<ChatBlockPart>()
            .Which.Block.Should().BeOfType<HabitListCard>().Subject;
        card.Items.Should().HaveCount(count);
        card.Read!.Completeness.Should().Be(completeness);
        card.Read.TotalCount.Should().Be(51);
        (card.Read.NextCursor is not null).Should().Be(limit == 50);
        card.Read.Scope.GetProperty("limit").GetInt32().Should().Be(limit);
        card.Read.RefreshToken.Should().NotBeNullOrWhiteSpace();
        AssertStoredComposition(result.Value);
        await AssertNoCompositionContinuation();
    }

    private GetHabitMonthTool G6HabitMonthTool()
    {
        Orbit.Tests.Shared.RepositoryProjections.HabitReads(_habitRepo);
        var calendar = new GetCalendarMonthQueryHandler(_habitRepo, _userDateService, _unitOfWork, repeatReminderReader: Substitute.For<IRepeatReminderReader>());
        _mediator.Send(Arg.Any<GetCalendarMonthQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => calendar.Handle(call.Arg<GetCalendarMonthQuery>(), call.Arg<CancellationToken>()));
        var month = new GetHabitMonthQueryHandler(_mediator, _userDateService);
        _mediator.Send(Arg.Any<GetHabitMonthQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => month.Handle(call.Arg<GetHabitMonthQuery>(), call.Arg<CancellationToken>()));
        return new GetHabitMonthTool(_mediator);
    }

    private GetCalendarOverviewTool G6RecoveryCalendarTool()
    {
        _mediator.Send(Arg.Any<GetCalendarEventsQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<List<CalendarEventItem>>(ErrorMessages.CalendarNotConnected));
        _mediator.Send(Arg.Any<GetCalendarAutoSyncStateQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.PayGateFailure<CalendarAutoSyncStateResponse>("Plan unavailable"));
        _mediator.Send(Arg.Any<GetCalendarSyncSuggestionsQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new List<CalendarSyncSuggestionItem>()));
        _mediator.Send(Arg.Any<GetUserCalendarsQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new List<UserCalendarItem>()));
        return new GetCalendarOverviewTool(_mediator);
    }

    private async Task AssertNoCompositionContinuation() => await _aiIntentService.DidNotReceive().ContinueWithToolResultsAsync(
        Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolCallResult>>(),
        Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());

    private static AiResponse CapturedCompositionPlan(string name)
    {
        using var capture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "CompositionFailures", name + ".json")));
        return new AiResponse
        {
            ToolCalls = capture.RootElement.GetProperty("toolCalls").EnumerateArray().Select((call, index) =>
                new AiToolCall(call.GetProperty("name").GetString()!, "capture_" + index,
                    WithCalendarWindow(call.GetProperty("name").GetString()!, call.GetProperty("arguments")))).ToArray(),
            ConversationContext = TestConversationContext
        };
    }

    private static JsonElement WithCalendarWindow(string tool, JsonElement arguments)
    {
        if (tool != "get_habit_month") return arguments.Clone();
        var node = System.Text.Json.Nodes.JsonNode.Parse(arguments.GetRawText())!.AsObject();
        node["window"] = "month";
        return JsonSerializer.SerializeToElement(node);
    }
}
