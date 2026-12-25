using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Tests.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private readonly IFailedTurnRecorder _failedTurns = Substitute.For<IFailedTurnRecorder>();

    private static Func<ModelTurn, Result<AiResponse>> SaysNothing() => _ => Result.Success(new AiResponse { ConversationContext = new() });

    private static AiToolCall WrongReading(string id = "wrong") => Call("create_habit", id, new { title = "Read", frequency_unit = "Fortnight" });

    [Fact]
    public async Task LoopOutcome_AModelThatSaysNothingTwice_FailsWithARefund()
    {
        ParentAccount("en");
        var model = PlayModel(SaysNothing(), SaysNothing(), Says("Too late."));

        var result = await CreateHandler().Handle(new(_userId, "Hi"), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be("AI_EMPTY_RESPONSE");
        model.Outputs.Should().ContainSingle();
        await _payGate.Received(1).RefundAiMessage(_userId, Arg.Any<DateOnly>(), Arg.Any<IUnitOfWork>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoopOutcome_ARoundThatStartsAgain_ShowsItsWordsOneTime()
    {
        ParentAccount("en");
        var screen = string.Empty;
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var write = call.ArgAt<Func<AiStreamEvent, Task>>(1);
            await write(AiStreamEvent.Delta("Hello A"));
            await write(AiStreamEvent.Reset());
            await write(AiStreamEvent.Delta("Hello Alex."));
            return Result.Success(new AiResponse { TextMessage = "Hello Alex.", ConversationContext = new() });
        });

        var result = await CreateHandler().Handle(new(_userId, "Hi", StreamSink: item =>
        {
            screen = item.Type == "reset" ? string.Empty : screen + item.Text;
            return Task.CompletedTask;
        }), default);

        screen.Trim().Should().Be("Hello Alex.").And.Be(result.Value.AiMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoopOutcome_ABlockInAStream_IsShownAtItsPlaceOnlyToAnAppThatReadsLiveBlocks(bool live)
    {
        ParentAccount("en");
        const string answer = "Before.\n```orbit\n{\"block\":\"chart\",\"kind\":\"bar\",\"title\":\"Pages\",\"points\":[{\"label\":\"Mon\",\"value\":1},{\"label\":\"Tue\",\"value\":2}]}\n```\nAfter.";
        var shown = new List<string>();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            foreach (var piece in answer.Chunk(9)) await call.ArgAt<Func<AiStreamEvent, Task>>(1)(AiStreamEvent.Delta(new string(piece)));
            return Result.Success(new AiResponse { TextMessage = answer, ConversationContext = new() });
        });

        var result = await CreateHandler().Handle(new(_userId, "Show my pages", ClientContext: new(SupportsParts: true, PartKinds: live ? ["chart"] : ["habitList"]),
            StreamSink: item => { shown.Add(item.Type == "delta" ? item.Text! : $"[{item.Type}]"); return Task.CompletedTask; }), default);

        string.Concat(shown).Trim().Should().Be(live ? "Before.\n[part]\nAfter." : "Before.\n\nAfter.");
        result.Value.Parts!.Select(part => part.GetType().Name).Should().Equal("ChatTextPart", live ? "ChatBlockPart" : "ChatTextPart", "ChatTextPart");
    }

    [Fact]
    public async Task LoopOutcome_ARefusedChangeThatNobodyRepairs_IsKeptForTheEvaluation()
    {
        ParentAccount("en");
        PlayModel(Calls(WrongReading()), Says("I could not add it."));

        var result = await CreateHandler().Handle(new(_userId, "Add a reading habit each fortnight"), default);

        result.IsSuccess.Should().BeTrue();
        await _failedTurns.Received(1).RecordAsync(Arg.Is<FailedTurn>(turn =>
            turn.UserId == _userId && turn.Message == "Add a reading habit each fortnight" && turn.ErrorCodes.Count == 1));
    }

    [Fact]
    public async Task LoopOutcome_ARefusedChangeThatTheModelRepairs_IsNotAFailedTurn()
    {
        ParentAccount("en");
        PlayModel(Calls(WrongReading()), Calls(CreateReading()), Says("Review it."));

        await CreateHandler().Handle(new(_userId, "Add a daily reading habit"), default);

        await _failedTurns.DidNotReceiveWithAnyArgs().RecordAsync(default!);
    }

    [Fact]
    public async Task LoopOutcome_AFailedModel_IsKeptWithItsCode()
    {
        ParentAccount("en");
        PlayModel(Fails());

        var result = await CreateHandler().Handle(new(_userId, "Hi"), default);

        await _failedTurns.Received(1).RecordAsync(Arg.Is<FailedTurn>(turn => turn.ErrorCodes.SequenceEqual(new[] { result.ErrorCode! })));
    }

    [Fact]
    public async Task LoopOutcome_AnAnswerWithNoChange_IsNotAFailedTurn()
    {
        ParentAccount("en");
        PlayModel(Says("Hello."));

        await CreateHandler().Handle(new(_userId, "Hi"), default);

        await _failedTurns.DidNotReceiveWithAnyArgs().RecordAsync(default!);
    }

    private static Func<ModelTurn, Result<AiResponse>> IsCut(string? text) =>
        _ => Result.Success(new AiResponse { TextMessage = text, IsTruncated = true, ConversationContext = new() });

    [Fact]
    public async Task LoopOutcome_ACutRoundWithNoWords_FailsWithARefund()
    {
        ParentAccount("en");
        PlayModel(IsCut(null));

        var result = await CreateHandler().Handle(new(_userId, "Plan my year"), default);

        result.ErrorCode.Should().Be("AI_EMPTY_RESPONSE");
        await _payGate.Received(1).RefundAiMessage(_userId, Arg.Any<DateOnly>(), Arg.Any<IUnitOfWork>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("I prepared this:\n```orbit\n{\"block\":\"habits\",\"ids\":[\"1a2b")]
    public async Task LoopOutcome_ACutRoundAfterAChange_KeepsTheChangeAndSaysThatTheAnswerIsPartial(string? text)
    {
        ParentAccount("en");
        PlayModel(Calls(CreateReading()), IsCut(text));

        var result = await CreateHandler().Handle(new(_userId, "Add reading and more"), default);

        result.Value.PendingOperations.Should().ContainSingle();
        result.Value.AiMessage.Should().EndWith("This response was cut off before completion, so the result is partial.").And.NotContain("1a2b");
    }

    [Fact]
    public async Task LoopOutcome_AFailureAfterTheChangesJoined_LeavesNothingToApprove()
    {
        var habits = ParentAccount("en");
        PlayModel(Calls(Describe(habits[0], "Quiet time"), CreateReading()), Says("Both changes wait for you."));
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns<Task<int>>(_ => throw new TimeoutException("database"));

        var act = () => CreateHandler().Handle(new(_userId, "Describe Post Lunch and add reading"), default);

        await act.Should().ThrowAsync<TimeoutException>();
        OpenRows().Should().Be(0, "nobody saw the card");
    }

    [Fact]
    public async Task LoopOutcome_AFieldThatIsThereTwoTimes_GoesBackToTheModel()
    {
        ParentAccount("en");
        var twice = new AiToolCall("create_habit", "twice", System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
            """{"title":"Read","title":"Run","frequency_unit":"Day","frequency_quantity":1}"""));
        var model = PlayModel(Calls(twice), Calls(CreateReading()), Says("Review it."));

        var result = await CreateHandler().Handle(new(_userId, "Add a daily reading habit"), default);

        model.Output("twice").Error().Should().Contain("two times");
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.EntityName.Should().Be("Read");
    }

    [Theory]
    [InlineData("\"{\\\"title\\\":\"")]
    [InlineData("[]")]
    public async Task LoopOutcome_ArgumentsThatAreNoObject_GoBackToTheModel(string arguments)
    {
        ParentAccount("en");
        var broken = new AiToolCall("create_habit", "broken", System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(arguments));
        var model = PlayModel(Calls(broken), Calls(CreateReading()), Says("Review it."));

        var result = await CreateHandler().Handle(new(_userId, "Add a daily reading habit"), default);

        model.Output("broken").Error().Should().Contain("one JSON object");
        result.Value.PendingOperations.Should().ContainSingle();
    }
}
