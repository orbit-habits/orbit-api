using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Loop;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// One turn of the loop with a model that plays a script. The tools, the executor, the previewer and the pending store are real.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private static readonly Guid UnknownHabitId = Guid.Parse("5d0c7a43-2f61-4b8e-9c3a-7e1f0b6d2a95");

    private sealed record ModelTurn(List<AiToolRequest> Requests, List<IReadOnlyList<AiToolOutput>> Outputs, List<string?> Notes, List<bool> AnswerNow)
    {
        public AiToolOutput Output(string callId) => Outputs.SelectMany(round => round).Last(output => output.CallId == callId);
    }

    private ModelTurn PlayModel(params Func<ModelTurn, Result<AiResponse>>[] steps)
    {
        var turn = new ModelTurn([], [], [], []);
        var next = 0;
        Result<AiResponse> Step() => steps[Math.Min(next++, steps.Length - 1)](turn);
        _aiIntentService.SendWithToolsAsync(Arg.Do<AiToolRequest>(turn.Requests.Add), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Step());
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Do<IReadOnlyList<AiToolOutput>>(turn.Outputs.Add), Arg.Do<string?>(turn.Notes.Add),
                Arg.Do<bool>(turn.AnswerNow.Add), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Step());
        return turn;
    }

    private static Func<ModelTurn, Result<AiResponse>> Says(string text) => _ => Result.Success(new AiResponse { TextMessage = text, ConversationContext = new() });

    private static Func<ModelTurn, Result<AiResponse>> Calls(params AiToolCall[] calls) =>
        _ => Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() });

    private static Func<ModelTurn, Result<AiResponse>> Fails() => _ => Result.Failure<AiResponse>(ErrorMessages.AiUnavailable);

    private static AiToolCall Describe(Habit habit, string text, string id = "describe") =>
        Call("update_habit", id, new { habit_id = habit.Id, description = text });

    private static AiToolCall CreateReading(string id = "create") =>
        Call("create_habit", id, new { title = "Read", frequency_unit = "Day", frequency_quantity = 1 });

    private int OpenRows() => _dbContext.PendingAgentOperations.Count(row => row.UserId == _userId && row.ConsumedAtUtc == null);

    [Fact]
    public async Task LoopTurn_ARead_GivesTheResultToTheModelAndTheAnswerToThePerson()
    {
        var habits = ParentAccount("en");
        var model = PlayModel(Calls(Call("query_habits", "read", new { search = "Post" })), Says("You have Post Lunch."));

        var result = await CreateHandler().Handle(new(_userId, "What do I have after lunch?"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be("You have Post Lunch.");
        result.Value.PendingOperations.Should().BeEmpty();
        model.Output("read").Error().Should().BeNull();
        model.Output("read").Text.Should().Contain(habits[0].Title).And.NotContain(habits[0].Id.ToString(), "the model reads short IDs");
        model.Requests.Should().ContainSingle().Which.SystemPrompt.Should().Be(LoopInstructions.Text);
        await _payGate.Received(1).TryConsumeAiMessage(_userId, _unitOfWork, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoopTurn_AShortIdInACall_ReachesTheToolAsTheFullId()
    {
        var habits = ParentAccount("en");
        PlayModel(Calls(Call("update_habit", "edit", new { habit_id = habits[0].Id.ToString()[..8], description = "Quiet time" })), Says("Review it."));

        var result = await CreateHandler().Handle(new(_userId, "Describe Post Lunch as quiet time"), default);

        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.EntityId.Should().Be(habits[0].Id);
    }

    [Fact]
    public async Task LoopTurn_TwoChanges_WaitInOneCardWithOneApproval()
    {
        var habits = ParentAccount("en");
        var model = PlayModel(Calls(Describe(habits[0], "Quiet time")), Calls(CreateReading()), Says("Both changes wait for you."));

        var result = await CreateHandler().Handle(new(_userId, "Describe Post Lunch as quiet time and add a daily reading habit"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var card = result.Value.PendingOperations.Should().ContainSingle().Subject;
        card.Items!.Select(item => item.EntityName).Should().BeEquivalentTo(habits[0].Title, "Read");
        _pendingOperationStore.Confirm(_userId, card.Id).Should().NotBeNull("one approval covers both changes");
        model.Output("create").Json().GetProperty("waiting_changes").GetArrayLength().Should().Be(2, "the model sees every change that waits");
        await _habitRepo.DidNotReceiveWithAnyArgs().AddAsync(default!, default);
    }

    [Fact]
    public async Task LoopTurn_TheSameChangeTwice_WaitsOneTime()
    {
        ParentAccount("en");
        var model = PlayModel(Calls(CreateReading("first")), Calls(CreateReading("second")), Says("It waits for you."));

        var result = await CreateHandler().Handle(new(_userId, "Add a daily reading habit"), default);

        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle();
        model.Output("second").Status().Should().Be("already_waiting");
        OpenRows().Should().Be(1);
    }

    [Fact]
    public async Task LoopTurn_ARefusedArgument_GoesBackToTheModelAndTheRepairWaits()
    {
        ParentAccount("en");
        var model = PlayModel(
            Calls(Call("create_habit", "wrong", new { title = "Read", frequency_unit = "Fortnight" })), Calls(CreateReading()), Says("Review it."));

        var result = await CreateHandler().Handle(new(_userId, "Add a daily reading habit"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        model.Output("wrong").Error().Should().NotBeNullOrWhiteSpace();
        model.Output("create").Status().Should().Be("waits_for_approval");
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.EntityName.Should().Be("Read");
        result.Value.AiMessage.Should().Be("Review it.");
    }

    [Fact]
    public async Task LoopTurn_AnUnknownTool_GivesAnErrorAndRunsNothing()
    {
        ParentAccount("en");
        var model = PlayModel(Calls(Call("drop_database", "bad", new { })), Says("I cannot do that."));

        var result = await CreateHandler().Handle(new(_userId, "Drop it"), default);

        model.Output("bad").Error().Should().Contain("drop_database");
        result.Value.AiMessage.Should().Be("I cannot do that.");
    }

    [Fact]
    public async Task LoopTurn_AHabitOfAnotherPerson_IsDeniedAndTheOtherChangeStillWaits()
    {
        var habits = ParentAccount("en");
        _ownership.GetDenialReasonAsync("bulk_skip_habits", _userId, Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns("target_not_owned:bulk_skip_habits:habit");
        var model = PlayModel(Calls(Describe(habits[0], "Quiet time"), Call("bulk_skip_habits", "skip", new { habit_ids = new[] { UnknownHabitId } })),
            Says("The description waits. I could not skip the other habit."));

        var result = await CreateHandler().Handle(new(_userId, "Describe Post Lunch and skip the other one"), default);

        model.Output("skip").Error().Should().NotBeNullOrWhiteSpace();
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.EntityId.Should().Be(habits[0].Id);
    }

    [Fact]
    public async Task LoopTurn_AWithdrawnChange_IsNotOnTheCardAndCannotBeApproved()
    {
        var habits = ParentAccount("en");
        var model = PlayModel(
            Calls(Describe(habits[0], "Quiet time"), CreateReading()),
            turn => Calls(Call(LoopTools.Withdraw, "withdraw", new { change_ids = new[] { turn.Output("describe").Json().GetProperty("change_id").GetString() } }))(turn),
            Says("Only the reading habit waits."));

        var result = await CreateHandler().Handle(new(_userId, "Describe Post Lunch, add reading. No, forget the description"), default);

        model.Output("withdraw").Status().Should().Be("withdrawn");
        model.Output("withdraw").Json().GetProperty("waiting_changes").GetArrayLength().Should().Be(1);
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.EntityName.Should().Be("Read");
        OpenRows().Should().Be(1, "the withdrawn change cannot be approved");
    }

    [Fact]
    public async Task LoopTurn_AWithdrawnChangeThatTheModelSendsAgain_WaitsAgain()
    {
        ParentAccount("en");
        var model = PlayModel(
            Calls(CreateReading("first")),
            turn => Calls(Call(LoopTools.Withdraw, "withdraw", new { change_ids = new[] { turn.Output("first").Json().GetProperty("change_id").GetString() } }))(turn),
            Calls(CreateReading("again")), Says("It waits."));

        var result = await CreateHandler().Handle(new(_userId, "Add reading. No. Yes, add it"), default);

        model.Output("again").Status().Should().Be("waits_for_approval");
        result.Value.PendingOperations.Should().ContainSingle();
    }

    [Fact]
    public async Task LoopTurn_AWaitingChangeThatTheModelSendsAgainAfterAWithdraw_IsOneTimeOnTheCard()
    {
        var habits = ParentAccount("en");
        var model = PlayModel(
            Calls(Describe(habits[0], "Quiet time"), CreateReading()),
            turn => Calls(Call(LoopTools.Withdraw, "withdraw", new { change_ids = new[] { turn.Output("describe").Json().GetProperty("change_id").GetString() } }))(turn),
            Calls(CreateReading("again")), Says("Only the reading habit waits."));

        var result = await CreateHandler().Handle(new(_userId, "Describe Post Lunch, add reading. No, only the reading"), default);

        model.Output("again").Json().GetProperty("waiting_changes").GetArrayLength().Should().Be(1);
        var card = result.Value.PendingOperations.Should().ContainSingle().Subject;
        card.Items.Should().ContainSingle().Which.EntityName.Should().Be("Read");
        _pendingOperationStore.Confirm(_userId, card.Id).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoopTurn_AChangeOfAnEarlierMessage_ClosesOnlyWhenTheAnswerReachesThePerson(bool answers)
    {
        ParentAccount("en");
        var client = new AgentClientContext(ConversationId: Guid.NewGuid());
        PlayModel(Calls(CreateReading()), Says("Review it."));
        var earlier = (await CreateHandler().Handle(new(_userId, "Add a daily reading habit", ClientContext: client), default))
            .Value.PendingOperations.Should().ContainSingle().Subject;
        PlayModel(
            turn => Calls(Call(LoopTools.Withdraw, "withdraw", new { change_ids = new[] { EarlierChangeId(turn) } }))(turn),
            answers ? Says("I took it back.") : Fails());

        var result = await CreateHandler().Handle(new(_userId, "Forget the reading habit", ClientContext: client), default);

        result.IsSuccess.Should().Be(answers);
        (_pendingOperationStore.GetExecution(_userId, earlier.Id) is null).Should().Be(answers);
    }

    private static string EarlierChangeId(ModelTurn turn) =>
        Regex.Match(turn.Requests[^1].DynamicContext!, @"\[(\w+)\] still waits").Groups[1].Value;

    [Fact]
    public async Task LoopTurn_AWithdrawOfAnUnknownChange_SaysThatItIsNotThere()
    {
        ParentAccount("en");
        var model = PlayModel(Calls(Call(LoopTools.Withdraw, "withdraw", new { change_ids = new[] { Guid.NewGuid().ToString() } })), Says("Nothing waits."));

        await CreateHandler().Handle(new(_userId, "Forget it"), default);

        model.Output("withdraw").Json().GetProperty("not_found").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task LoopTurn_TheLastRound_AsksForTheAnswerWithNoMoreTools()
    {
        ParentAccount("en");
        var number = 0;
        var model = PlayModel([.. Enumerable.Range(1, 24).Select(_ => (Func<ModelTurn, Result<AiResponse>>)(turn =>
            Calls(Call("query_habits", "read_" + number++, new { search = "Post" }))(turn))), Says("This is what I found.")]);

        var result = await CreateHandler().Handle(new(_userId, "Look everywhere"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be("This is what I found.");
        model.AnswerNow.Should().HaveCount(24);
        model.AnswerNow.Take(23).Should().OnlyContain(last => !last);
        model.AnswerNow[^1].Should().BeTrue();
        model.Notes[^1].Should().Contain("Write the answer to the person now");
    }

    [Fact]
    public async Task LoopTurn_AModelThatNeverAnswers_FailsAndLeavesNoChange()
    {
        ParentAccount("en");
        var number = 0;
        PlayModel(turn => number++ == 0 ? Calls(CreateReading())(turn) : Calls(Call("query_habits", "read_" + number, new { search = "Post" }))(turn));

        var result = await CreateHandler().Handle(new(_userId, "Add reading"), default);

        result.IsFailure.Should().BeTrue();
        number.Should().Be(25);
        OpenRows().Should().Be(0);
    }

    [Fact]
    public async Task LoopTurn_TheTokenLimit_EndsTheRounds()
    {
        ParentAccount("en");
        var model = PlayModel(_ => Result.Success(new AiResponse
        {
            ToolCalls = [Call("query_habits", "read", new { search = "Post" })],
            ConversationContext = new(),
            RequestBudgetTokenCount = AppConstants.MaxAiRequestTotalTokens
        }), Says("Here is what I have."));

        var result = await CreateHandler().Handle(new(_userId, "Look everywhere"), default);

        result.Value.AiMessage.Should().Be("Here is what I have.");
        model.AnswerNow.Should().Equal(true);
    }

    [Fact]
    public async Task LoopTurn_AModelThatSaysNothing_IsAskedForTheAnswer()
    {
        ParentAccount("en");
        var model = PlayModel(_ => Result.Success(new AiResponse { ConversationContext = new() }), Says("Hello."));

        var result = await CreateHandler().Handle(new(_userId, "Hi"), default);

        result.Value.AiMessage.Should().Be("Hello.");
        model.Notes.Should().Equal("Write the answer to the person now.");
    }

    [Fact]
    public async Task LoopTurn_AFailedModel_TakesBackTheChangesOfTheTurnAndKeepsTheEarlierOnes()
    {
        ParentAccount("en");
        PlayModel(Calls(CreateReading()), Says("Review it."));
        var earlier = (await CreateHandler().Handle(new(_userId, "Add a daily reading habit"), default)).Value.PendingOperations!.Single();
        PlayModel(Calls(Call("create_habit", "walk", new { title = "Walk", frequency_unit = "Day", frequency_quantity = 1 })), Fails());

        var result = await CreateHandler().Handle(new(_userId, "Add a daily walk"), default);

        result.IsFailure.Should().BeTrue();
        _pendingOperationStore.IsAwaitingConfirmation(_userId, earlier.Id).Should().BeTrue("the failed turn touches no earlier change");
        OpenRows().Should().Be(1, "nobody saw the change of the failed turn, so nobody can approve it");
        await _payGate.Received(1).RefundAiMessage(_userId, Arg.Any<DateOnly>(), Arg.Any<IUnitOfWork>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoopTurn_ACancelledTurn_TakesBackItsChanges()
    {
        ParentAccount("en");
        using var cancellation = new CancellationTokenSource();
        PlayModel(Calls(CreateReading()), _ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });

        var act = () => CreateHandler().Handle(new(_userId, "Add a daily reading habit"), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        OpenRows().Should().Be(0);
    }

    [Fact]
    public async Task LoopTurn_TheNextMessage_TellsTheModelOnlyTheChangeThatThePersonSaw()
    {
        ParentAccount("en");
        var client = new AgentClientContext(ConversationId: Guid.NewGuid());
        PlayModel(Calls(CreateReading()), Says("Review it."));
        await CreateHandler().Handle(new(_userId, "Add a daily reading habit", ClientContext: client), default);
        PlayModel(Calls(Call("create_habit", "walk", new { title = "Walk", frequency_unit = "Day", frequency_quantity = 1 })), Fails());
        await CreateHandler().Handle(new(_userId, "Add a daily walk", ClientContext: client), default);
        var model = PlayModel(Says("The reading habit still waits."));

        await CreateHandler().Handle(new(_userId, "What did you prepare?", ClientContext: client), default);

        model.Requests.Should().ContainSingle().Which.DynamicContext.Should().Contain("still waits for the approval").And.Contain("Read").And.NotContain("Walk");
    }
}
