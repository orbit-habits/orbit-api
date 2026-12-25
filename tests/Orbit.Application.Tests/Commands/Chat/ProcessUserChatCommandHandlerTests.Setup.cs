using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>The data, the client and the executor that the chat turns of these tests share.</summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private readonly IConversationOfferStore _offers = Substitute.For<IConversationOfferStore>();
    private readonly IFailedTurnRecorder _failedTurns = Substitute.For<IFailedTurnRecorder>();

    private static AgentClientContext OfferClient(string locale) => new(Locale: locale, SupportsParts: true,
        PartKinds: ["habitList", "goalList"], SupportsHabitListCard: true, SupportsGoalListCard: true,
        SupportsDatedHabitListCard: true, SupportsSkippedHabitRows: true, SupportsHabitListDoneStatus: true,
        SupportsPendingOperationChanges: true, SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());

    private void SetupHabits(params Habit[] habits)
    {
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToArray());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.ArgAt<Expression<Func<Habit, bool>>>(0).Compile()).ToArray());
    }

    private List<AgentExecuteOperationRequest> HoldWrites(QueryHabitsTool query, params IAiTool[] writes)
    {
        var blocks = UseProductionReadExecutor(query);
        var held = HoldReplayWrites(writes);
        var executor = Orbit.Application.Tests.Chat.ReadBlockScopeTests.CreateExecutor(query, blocks);
        _operationExecutor.ExecuteAsync(Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == query.Name),
                Arg.Any<CancellationToken>())
            .Returns(call => executor.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>()));
        return held;
    }

    /// <summary>A turn that sends the read, then each round of writes in its own model response.</summary>
    private async Task<(Result<ChatResponse> Result, List<AgentExecuteOperationRequest> Held)> RunWriteRoundsAsync(
        string message, AiToolCall read, string language, Habit[] habits, params AiToolCall[][] rounds)
    {
        var user = User.Create("Reader", "reader@example.test").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
        SetupHabits(habits);
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var delete = new BulkDeleteHabitsTool(_mediator, _habitRepo);
        var deleteOne = new DeleteHabitTool(_mediator, _habitRepo);
        var update = new BulkUpdateHabitsTool(_mediator);
        var updateOne = new UpdateHabitTool(_habitRepo, _userDateService, _mediator);
        var handler = CreateHandler(query, delete, deleteOne, update, updateOne);
        var held = HoldWrites(query, delete, deleteOne, update, updateOne);
        SetupAiResponse(new AiResponse { ConversationContext = TestConversationContext, ToolCalls = [read] });
        var replies = rounds.Select(round => Result.Success(new AiResponse { ConversationContext = TestConversationContext, ToolCalls = round }))
            .Append(Result.Success(new AiResponse { TextMessage = "Review the changes." })).ToArray();
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(),
                Arg.Any<IReadOnlyList<AiToolOutput>>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(replies[0], replies[1..]);
        var result = await handler.Handle(new ProcessUserChatCommand(UserId, message,
            ClientContext: new(SupportsParts: true, PartKinds: ["habitList", "choice"], SupportsHabitListCard: true,
                SupportsDatedHabitListCard: true)), default);
        return (result, held);
    }

    private void EnableParts() => _featureFlagService
        .GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
        .Returns(["ai_block_first", "ai_conversation_recording"]);

    private MediatR.IMediator HabitCommands => Orbit.Tests.Shared.HabitToolCommandMediator.Create(
        _habitRepo, _tagRepo, _goalRepo, _userDateService, _payGate, _unitOfWork);

    /// <summary>Each preview that <see cref="HoldReplayWrites"/> prepared, by its id, with the request that prepared it.</summary>
    private readonly Dictionary<Guid, (AgentExecuteOperationRequest Request, PendingAgentOperation Preview)> _heldPreviews = [];

    private List<AgentExecuteOperationRequest> HoldReplayWrites(params IAiTool[] tools)
    {
        var registry = new AiToolRegistry(tools);
        var previewer = new PendingOperationChangePreviewer(_habitRepo, _goalRepo, _tagRepo, _userDateService, registry);
        var held = new List<AgentExecuteOperationRequest>();
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var request = call.Arg<AgentExecuteOperationRequest>();
            held.Add(request);
            var preview = (await previewer.PreviewAsync(UserId, request.OperationId, request.Arguments)).Value;
            var pending = new PendingAgentOperation(Guid.NewGuid(), request.OperationId, request.OperationId, request.OperationId,
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10),
                Changes: preview?.Changes, ChangeTargetCount: preview?.ChangeTargetCount, Items: preview?.Items, PreviewFingerprint: preview?.PreviewFingerprint);
            _heldPreviews[pending.Id] = (request, pending);
            return new AgentExecuteOperationResponse(new AgentOperationResult(request.OperationId, request.OperationId,
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation), PendingOperation: pending);
        });
        return held;
    }

    /// <summary>The card that the first read of a turn gives, as the model puts it in its answer.</summary>
    private const string FirstCard = "```orbit\n{\"block\":\"card\",\"id\":\"card1\"}\n```";

    private void AnswerAfterTools(string text) =>
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = text }));

    private void LoseModeration() => _moderation.CheckTextAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
        .Returns(new ModerationResult(false, true, []));

    private Habit[] SetupPortugueseAccount()
    {
        var user = User.Create("Test", "test@example.com").Value;
        user.SetLanguage("pt-BR");
        SetupUserAndPayGate(user);
        var habits = new[] { CreateHabit("Beber água"), CreateHabit("Ler 10 minutos"), CreateHabit("Academia") };
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        return habits;
    }

    private static AiResponse CapturedCall(string name)
    {
        using var capture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "CompositionFailures", name + ".json")));
        return new AiResponse
        {
            ToolCalls = capture.RootElement.GetProperty("toolCalls").EnumerateArray().Select((call, index) =>
                new AiToolCall(call.GetProperty("name").GetString()!, "capture_" + index, call.GetProperty("arguments").Clone())).ToArray(),
            ConversationContext = TestConversationContext
        };
    }

    private static AiToolCall DeleteCall(IEnumerable<Habit> habits) => new("bulk_delete_habits", "delete",
        JsonSerializer.SerializeToElement(new { habit_ids = habits.Select(habit => habit.Id) }));

    /// <summary>What the loop sent to the model about the one call of the turn.</summary>
    private AiToolOutput SentOutput() => _aiIntentService.ReceivedCalls()
        .First(call => call.GetMethodInfo().Name == nameof(IAiIntentService.ContinueAsync))
        .GetArguments()[1].Should().BeAssignableTo<IReadOnlyList<AiToolOutput>>().Subject.Single();
}
