using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Tests.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private void ReplayGateEightLookup(string capture, Habit[] habits)
    {
        var readBlocks = new ReadBlockFactory(_userDateService, Substitute.For<IReadQueryTokenService>(), _userRepo);
        var readExecutor = Substitute.For<IAgentOperationExecutor>();
        readExecutor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.Arg<AgentExecuteOperationRequest>();
                var ct = call.Arg<CancellationToken>();
                return await _executor.ExecuteAsync(request with
                {
                    Arguments = (await readBlocks.ResolveAsync(request.OperationId, request.Arguments, request.UserId, ct)).Value
                }, ct);
            });
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IAgentOperationExecutor)).Returns(readExecutor);
        var scope = Substitute.For<IServiceScope>();
        scope.ServiceProvider.Returns(services);
        _scopeFactory.CreateScope().Returns(scope);
        _userDateService.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(GateSevenToday);
        _featureFlagService.GetEnabledKeysForUserAsync(_userId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiBlockFirst]);
        _scheduleLogReader.ReadDaysAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateOnly>(),
            Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns([new HabitScheduleLogDay(habits[^1].Id, GateSevenToday, 0, 1, true)]);
        var calls = GateEightCapture(capture).GetProperty("toolCalls").EnumerateArray().Select((call, index) =>
        {
            var arguments = JsonNode.Parse(call.GetProperty("arguments").GetRawText())!.AsObject();
            var name = call.GetProperty("name").GetString()!;
            if (arguments["habit_id"]?.ToString() == "[redacted]")
                arguments["habit_id"] = (name == "update_habit" ? habits[0] : habits[^1]).Id.ToString();
            return new AiToolCall(name, "gate_eight_" + index, JsonSerializer.SerializeToElement(arguments));
        }).ToArray();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = calls.Where(call => call.Name == "query_habits").ToArray(), ConversationContext = new() }));
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls = calls.Where(call => call.Name != "query_habits").ToArray(),
                TextMessage = calls.All(call => call.Name == "query_habits") ? ModelAnswer : null,
                ConversationContext = new()
            }), Result.Success(new AiResponse { TextMessage = ModelAnswer }));
    }

    private static string GateEightLookupMessage(string language, Habit[] habits) => language == "en"
        ? $"Rename Water ({habits[0].Id}) to Drink water, and skip Walk ({habits[^1].Id}) for today."
        : $"é, então, a Caminhada, id {habits[^1].Id}, hoje não vai dar não, pula só hoje tá, não apaga";

    [Theory]
    [InlineData("en", "compound-update-skip-en-r1", 2)]
    [InlineData("pt-BR", "voice-pt-r3", 1)]
    public async Task GateEight_CapturedWritesFollowSkippedLookupAndShareOnePreview(string language, string capture, int count)
    {
        var habits = GateSevenAccount(language);
        ReplayGateEightLookup(capture, habits);

        var result = await CreateHandler().Handle(new(_userId, GateEightLookupMessage(language, habits),
            ClientContext: new(SupportsParts: true, SupportsPendingOperationChanges: true, Locale: language)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be(ModelAnswer);
        result.Value.Parts.Should().Equal(new ChatTextPart(ModelAnswer));
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        pending.Items.Should().HaveCount(count);
        var skip = pending.Items!.Single(item => item.EntityId == habits[^1].Id);
        skip.Fields.Should().Contain(field => field.Field == "action" && field.ProposedValue!.Value.GetString() == "skip");
        skip.Fields.Should().Contain(field => field.Field == "date" && field.NewValue == "2026-10-28");
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        if (count == 2)
        {
            AccountChangeSet.Read(stored.Arguments)!.Select(member => member.OperationId).Should().Equal("update_habit", "bulk_skip_habits");
            pending.Items.Single(item => item.EntityId == habits[0].Id).Fields.Should()
                .Contain(field => field.Field == "title" && field.NewValue == "Drink water");
        }
        else
            stored.OperationId.Should().Be("bulk_skip_habits");
        SentOutputs().Select(output => output.Error()).Should().OnlyContain(error => error == null);
        await _mediator.DidNotReceive().Send(Arg.Any<SkipHabitCommand>(), Arg.Any<CancellationToken>());
    }
}
