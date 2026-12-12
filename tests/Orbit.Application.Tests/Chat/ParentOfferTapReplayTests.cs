using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("en", "Log Morning for 04/03/2026.")]
    [InlineData("pt-BR", "Registre Morning em 03/04/2026.")]
    public async Task ParentOfferTap_RunsTheOfferPromptWithoutAWriteAndGoesStaleOnceTheParentIsLogged(string locale, string prompt)
    {
        SetupUserAndPayGate();
        EnableComposition();
        SetupAiResponse(new AiResponse { TextMessage = "Ready." });
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Morning", FrequencyUnit.Day, 1, Today)).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Water", FrequencyUnit.Day, 1, Today,
            ParentHabitId: parent.Id)).Value;
        SetupOfferHabits(parent, child);
        var logs = new List<HabitScheduleLogDay> { new(child.Id, Today, 1, 0, true) };
        _scheduleLogReader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(),
            Arg.Any<CancellationToken>()).Returns(_ => logs.ToArray());
        var client = OfferClient(locale);
        var fact = ParentResolutionOffer.Offer(new ParentResolution(parent.Id, parent.Title, IsBad: false, IsSkip: false),
            Today, Today, locale);
        _offers.FindIssuedAsync(UserId, client.ConversationId!.Value, fact.Action.OfferKey, Arg.Any<CancellationToken>()).Returns(fact);
        _offers.DismissedAsync(UserId, client.ConversationId.Value, Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
        var tap = new ProcessUserChatCommand(UserId, "Select this action.", ClientContext: client with { SelectedOfferKey = fact.Action.OfferKey });

        var selected = await CreateHandler().Handle(tap, default);

        selected.IsSuccess.Should().BeTrue(selected.Error);
        var request = _aiIntentService.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "SendWithToolsAsync")
            .Select(call => (AiToolRequest)call.GetArguments()[0]!).First();
        request.UserMessage.Should().Be(prompt);
        request.DynamicContext.Should().Contain("Prepare a log preview for the typed habit on its supplied local date.")
            .And.Contain("\"EntityId\":\"" + parent.Id + "\"");
        selected.Value.PendingOperations.Should().BeNullOrEmpty();
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());

        logs.Add(new(parent.Id, Today, 1, 0, true));
        _aiIntentService.ClearReceivedCalls();

        var stale = await CreateHandler().Handle(tap, default);

        stale.IsFailure.Should().BeTrue();
        stale.Error.Should().Be("stale_offer");
        await _aiIntentService.DidNotReceiveWithAnyArgs().SendWithToolsAsync(default!, default, default);
        await _operationExecutor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ParentOfferTap_WithASameTitledHabit_PreparesOnePreviewForTheOfferedHabit(string locale)
    {
        using var turn = SetupTwinParentTap(locale);
        ReplyWithReadThenLog(turn.Parent.Id);

        var result = await turn.Handler.Handle(turn.Tap, default);

        result.IsSuccess.Should().BeTrue(result.Error);
        turn.Held.Should().ContainSingle().Which.Arguments.GetProperty("habit_id").GetGuid().Should().Be(turn.Parent.Id);
        await ShouldPassTheRealArgumentCheck(turn);
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle()
            .Which.EntityId.Should().Be(turn.Parent.Id);
        result.Value.Parts?.OfType<ChatBlockPart>().Should().NotContain(part =>
            part.Kind == AiBlockKinds.Choice || part.Kind == AiBlockKinds.PickList || part.Kind == AiBlockKinds.Question);
        await _blockStore.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
        var read = _aiIntentService.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "ContinueWithToolResultsAsync")
            .Select(call => (IReadOnlyList<AiToolCallResult>)call.GetArguments()[1]!).First().Single();
        JsonSerializer.Serialize(read.Payload).Should().NotContain("selection_required");
        var request = _aiIntentService.ReceivedCalls().SelectMany(call => call.GetArguments().OfType<AiToolRequest>()).First();
        JsonSerializer.Serialize(request).Should().NotContain(SharedTarget(turn.Parent.Id))
            .And.Contain(SharedTarget(turn.Twin.Id));
    }

    [Fact]
    public async Task ParentOfferTap_AWriteToTheSameTitledHabit_StillAsks()
    {
        using var turn = SetupTwinParentTap("en");
        ReplyWithReadThenLog(turn.Twin.Id);

        var result = await turn.Handler.Handle(turn.Tap, default);

        result.IsSuccess.Should().BeTrue(result.Error);
        turn.Held.Should().BeEmpty();
        result.Value.PendingOperations.Should().BeNullOrEmpty();
        result.Value.AiMessage.Should().EndWith("?");
    }

    [Fact]
    public async Task ParentOfferTap_TheTypedRequestOnTheSameAccount_StillAsks()
    {
        using var turn = SetupTwinParentTap("en");
        ReplyWithReadThenLog(turn.Parent.Id);
        var typed = turn.Tap with { Message = "Log Morning", ClientContext = turn.Tap.ClientContext! with { SelectedOfferKey = null } };

        var result = await turn.Handler.Handle(typed, default);

        result.IsSuccess.Should().BeTrue(result.Error);
        turn.Held.Should().BeEmpty();
        result.Value.PendingOperations.Should().BeNullOrEmpty();
        result.Value.Parts.Should().ContainSingle().Which.Should().BeOfType<ChatBlockPart>().Which.Kind.Should().Be(AiBlockKinds.PickList);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ParentOfferTap_OnTheChangePlanPath_PreparesThePreviewWithNoAskNeeded(string locale)
    {
        using var turn = SetupTwinParentTap(locale);
        _featureFlagService.GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiChangePlan]);
        SetupAiResponse(ChangeList(null, true, ("log", "bulk_log_habits", new { filter = new { habit_ids = new[] { turn.Parent.Id } } })));
        ContinueWithReadDirective("Ready.");

        var result = await turn.Handler.Handle(turn.Tap, default);

        result.IsSuccess.Should().BeTrue(result.Error);
        await ShouldPassTheRealArgumentCheck(turn);
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle()
            .Which.EntityId.Should().Be(turn.Parent.Id);
    }

    private static async Task ShouldPassTheRealArgumentCheck(TwinParentTap turn)
    {
        var write = turn.Held.Should().ContainSingle().Which;
        var tool = turn.Writes.Single(candidate => candidate.Name == write.OperationId);
        var check = await ((IArgumentCheckTool)tool).CheckArgumentsAsync(write.Arguments, UserId, default);
        check.IsSuccess.Should().BeTrue(check.Error);
    }

    private static string SharedTarget(Guid id) =>
        JsonSerializer.Serialize("{\"id\":\"" + id + "\",\"title\":\"Morning\",\"sharesTitle\":true}").Trim('"');

    private sealed record TwinParentTap(ProcessUserChatCommandHandler Handler, ProcessUserChatCommand Tap,
        Habit Parent, Habit Twin, List<AgentExecuteOperationRequest> Held, IReadOnlyList<IAiTool> Writes,
        ChatToolPipeline Pipeline) : IDisposable
    {
        public void Dispose() => Pipeline.Dispose();
    }

    private TwinParentTap SetupTwinParentTap(string locale)
    {
        SetupUserAndPayGate();
        EnableComposition();
        var parent = CreateHabit("Morning");
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Water", FrequencyUnit.Day, 1, Today,
            ParentHabitId: parent.Id)).Value;
        var twin = CreateHabit("Morning");
        SetupOfferHabits(parent, child, twin);
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(parent);
        _scheduleLogReader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(),
            Arg.Any<CancellationToken>()).Returns([new HabitScheduleLogDay(child.Id, Today, 1, 0, true)]);
        var pipeline = new ChatToolPipeline();
        pipeline.Habits.AddRange([parent, child, twin]);
        pipeline.UserDates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var client = OfferClient(locale) with { PartKinds = ["habitList", "goalList", "choice", "pickList", "question"] };
        var fact = ParentResolutionOffer.Offer(new ParentResolution(parent.Id, parent.Title, IsBad: false, IsSkip: false),
            Today, Today, locale);
        _offers.FindIssuedAsync(UserId, client.ConversationId!.Value, fact.Action.OfferKey, Arg.Any<CancellationToken>()).Returns(fact);
        _offers.DismissedAsync(UserId, client.ConversationId.Value, Arg.Any<CancellationToken>()).Returns(new HashSet<string>());
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var planner = new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(), Substitute.For<IIdempotencyStore>(), _unitOfWork);
        var log = new LogHabitTool(pipeline.Mediator, _habitRepo, _userDateService);
        var bulkLog = new BulkLogHabitsTool(pipeline.Mediator, _habitRepo, _userDateService, planner);
        var ask = new AskTool(new BulkCreateHabitsTool(pipeline.Mediator), bulkLog,
            new BulkSkipHabitsTool(pipeline.Mediator, _habitRepo, _userDateService, planner), _userDateService);
        var handler = CreateHandler(query, log, bulkLog, ask);
        var held = HoldSelectionReplayWrites(query, log, bulkLog);
        return new TwinParentTap(handler,
            new ProcessUserChatCommand(UserId, "Select this action.", ClientContext: client with { SelectedOfferKey = fact.Action.OfferKey }),
            parent, twin, held, [log, bulkLog], pipeline);
    }

    private void ReplyWithReadThenLog(Guid habitId)
    {
        SetupAiResponse(new AiResponse
        {
            ConversationContext = TestConversationContext,
            ToolCalls = [new("query_habits", "lookup",
                ParseArguments("""{"search":"Morning","for_selection":true,"orbit_read_complete":false}"""))]
        });
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ConversationContext = TestConversationContext,
                ToolCalls = [new("log_habit", "log", JsonSerializer.SerializeToElement(new { habit_id = habitId }))]
            }), Result.Success(new AiResponse { TextMessage = "Review the change." }));
    }
}
