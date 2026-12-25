using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.Common;

namespace Orbit.Application.Tests.Commands.Chat;

public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("mixed-en-r3", "en")]
    [InlineData("mixed-pt-BR-r2", "pt-BR")]
    [InlineData("reuse-en-r1", "en")]
    [InlineData("reuse-en-r2", "en")]
    [InlineData("reuse-en-r3", "en")]
    [InlineData("reuse-pt-BR-r2", "pt-BR")]
    public async Task BrainDump_GateNineCaptureKeepsIdentityAndEffectiveStartDate(string name, string language)
    {
        SetupUserAndPayGate();
        EnableParts();
        var today = new DateOnly(2026, 10, 29);
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(today);
        var existing = Habit.Create(new(HabitSchedule.Recurring, UserId,
            language == "en" ? "Water" : "Beber água", FrequencyUnit.Day, 1, today)).Value;
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { existing }.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToArray());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => new[] { existing }.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToArray());
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "BrainDumps", "g9a-brain-dump-" + name + ".json")).Replace("[redacted]", existing.Id.ToString()));
        var calls = BrainDumpCalls(fixture);
        var bulk = new BulkCreateHabitsTool(HabitCommands);
        var query = new QueryHabitsTool(_habitRepo, _userRepo, _userDateService, _scheduleLogReader);
        var handler = CreateHandler(query, bulk);
        var held = HoldBrainDumpWithReads(bulk, query);
        var reads = calls.Where(call => call.Name != bulk.Name).ToArray();
        var write = new AiResponse { ToolCalls = calls.Where(call => call.Name == bulk.Name).ToArray(), ConversationContext = new() };
        SetupAiResponse(reads.Length == 0 ? write : new AiResponse { ToolCalls = reads, ConversationContext = new() });
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(reads.Length == 0 ? new AiResponse { TextMessage = "Review the items." } : write),
                Result.Success(new AiResponse { TextMessage = "Review the items." }));

        var result = await handler.Handle(new(UserId, fixture.RootElement.GetProperty("message").GetString()!,
            ClientContext: new(SupportsParts: true, SupportsPendingOperationChanges: true,
                SupportsHabitListCard: true, PartKinds: ["habitList"], Locale: language)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        held.Should().ContainSingle();
        var preview = result.Value.PendingOperations.Should().ContainSingle().Subject;
        var stretch = preview.Items![1];
        stretch.HabitType.Should().Be("Habit");
        stretch.Fields.Should().ContainSingle(field => field.Field == "due_date" && field.NewValue == "2026-10-29");
        stretch.Fields.Should().ContainSingle(field => field.Field == "due_time" && field.NewValue == "08:00");
        if (stretch.Fields.Any(field => field.Field == "start_date"))
        {
            stretch.Fields.Single(field => field.Field == "start_date").IsEditable.Should().BeTrue();
            stretch.Fields.Single(field => field.Field == "due_date").IsEditable.Should().BeFalse();
        }
        if (preview.Items.Count == 3)
        {
            var reused = preview.Items[2];
            reused.EntityId.Should().Be(existing.Id);
            reused.EntityName.Should().Be(existing.Title);
            reused.Fields.Single(field => field.Field == "habit_id").ProposedValue!.Value.GetGuid().Should().Be(existing.Id);
            reused.Fields.Single(field => field.Field == "title").NewValue.Should().Be(existing.Title);
        }
        result.Value.AiMessage.Should().Be("Review the items.");
        var replay = JsonSerializer.Deserialize<ChatResponse>(JsonSerializer.Serialize(result.Value,
            ChatStreamEvent.SerializerOptions), ChatStreamEvent.SerializerOptions)!;
        ChatStreamEvent.Final(replay).ToJson().Should().Be(ChatStreamEvent.Final(result.Value).ToJson());
    }

    private static AiToolCall[] BrainDumpCalls(JsonDocument fixture) => fixture.RootElement.GetProperty("toolCalls")
        .EnumerateArray().Select((call, index) => new AiToolCall(call.GetProperty("name").GetString()!,
            "capture-" + index, call.GetProperty("arguments").Clone())).ToArray();

    private List<AgentExecuteOperationRequest> HoldBrainDumpWithReads(IAiTool bulk, params IAiTool[] reads)
    {
        var blocks = UseProductionReadExecutor(reads);
        var executors = reads.ToDictionary(tool => tool.Name,
            tool => Orbit.Application.Tests.Chat.ReadBlockScopeTests.CreateExecutor(tool, blocks));
        var previewer = new PendingOperationChangePreviewer(_habitRepo, _goalRepo, _tagRepo,
            _userDateService, new AiToolRegistry([bulk]));
        var held = new List<AgentExecuteOperationRequest>();
        _operationExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var request = call.Arg<AgentExecuteOperationRequest>();
            var ct = call.Arg<CancellationToken>();
            if (request.OperationId != bulk.Name)
                return await executors[request.OperationId].ExecuteAsync(request, ct);
            held.Add(request);
            var preview = (await previewer.PreviewAsync(UserId, request.OperationId, request.Arguments, ct)).Value!;
            var pending = new PendingAgentOperation(Guid.NewGuid(), bulk.Name, bulk.Name, bulk.Name,
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10),
                Changes: preview.Changes, ChangeTargetCount: preview.ChangeTargetCount, Items: preview.Items,
                PreviewFingerprint: preview.PreviewFingerprint);
            return new AgentExecuteOperationResponse(new(bulk.Name, bulk.Name, AgentRiskClass.Low,
                AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation), PendingOperation: pending);
        });
        return held;
    }
}
