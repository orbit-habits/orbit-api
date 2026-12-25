using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task PreviewDates_CurrentAccountCalendarOverridesOlderPreviewContext(string language)
    {
        ParentAccount(language);
        var localToday = new DateOnly(2026, 10, 28);
        _userDateService.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(localToday.AddDays(-1));
        var captured = GateSixCapture("composition-medical-batch-en-r1").GetProperty("toolCalls")[0];
        ScriptToolCall(captured.GetProperty("arguments").GetRawText(), "bulk_create_habits");
        var handler = CreateHandler();
        var older = await handler.Handle(new(_userId, "Prepare the medical appointments"), default);
        older.IsSuccess.Should().BeTrue(older.Error);
        var oldId = older.Value.PendingOperations!.Single().Id;
        var oldArguments = _pendingOperationStore.GetExecution(_userId, oldId)!.Arguments.GetRawText();
        _userDateService.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(localToday);
        var args = JsonNode.Parse(captured.GetProperty("arguments").GetRawText())!.AsObject();
        args["habits"]![0]!["due_date"] = "2026-10-27";
        args["habits"]![2]!["due_date"] = "2026-10-28";
        args["habits"]![2]!["start_date"] = "2026-10-28";
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<AiToolRequest>();
                request.AccountContext.Should().Contain("2026-10-28");
                return Result.Success(new AiResponse
                {
                    ToolCalls = [new("bulk_create_habits", "medical", JsonSerializer.SerializeToElement(args))],
                    ConversationContext = new()
                });
            });

        var result = await handler.Handle(new(_userId, language == "en"
            ? "The cholesterol exam was yesterday at 15:50. Start preparation today for the blood tests on 10/30 at 13:30."
            : "O exame de colesterol foi ontem às 15:50. Comece o preparo hoje para os exames de sangue de 30/10 às 13:30.",
            ClientContext: new(Locale: language, SupportsParts: true, SupportsPendingOperationChanges: true)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        pending.Id.Should().NotBe(oldId);
        pending.Items!.Select(item => item.Fields.Single(field => field.Field == "due_date").NewValue)
            .Should().Equal("2026-10-27", "2026-10-30", "2026-10-28", "2026-10-29", "2026-10-30");
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!.Arguments.GetProperty("habits");
        stored[0].GetProperty("due_date").GetString().Should().Be("2026-10-27");
        stored[2].GetProperty("due_date").GetString().Should().Be("2026-10-28");
        stored[1].GetProperty("due_date").GetString().Should().Be("2026-10-30");
        stored[2].GetProperty("end_date").GetString().Should().Be("2026-10-30");
        _pendingOperationStore.GetExecution(_userId, oldId)!.Arguments.GetRawText().Should().Be(oldArguments);
        result.Value.AiMessage.Should().Be(ModelAnswer);
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task PreviewIdentity_FreshSkipKeepsAnUnrelatedPendingPreview(string language)
    {
        var habits = ParentAccount(language);
        ScriptToolCall(JsonSerializer.Serialize(new { habit_id = habits[0].Id }), "skip_habit");
        var handler = CreateHandler();
        var first = await handler.Handle(new(_userId, "Skip Post Lunch today"), default);
        first.IsSuccess.Should().BeTrue(first.Error);
        var older = first.Value.PendingOperations!.Single();
        var original = _pendingOperationStore.GetExecution(_userId, older.Id)!.Arguments.GetRawText();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls = [new("skip_habit", "fresh_skip", JsonSerializer.SerializeToElement(new
                    {
                        habit_id = habits[1].Id
                    }))],
                ConversationContext = new()
            }));

        var result = await handler.Handle(new(_userId, language == "en"
            ? $"Uh, {habits[1].Title}, id {habits[1].Id}, I cannot today, skip just today, do not delete."
            : $"É, então, {habits[1].Title}, id {habits[1].Id}, hoje não vai dar não, pula só hoje tá, não apaga.",
            ClientContext: new(Locale: language, SupportsParts: true, SupportsPendingOperationChanges: true)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        pending.Id.Should().NotBe(older.Id);
        pending.Items.Should().ContainSingle().Which.EntityId.Should().Be(habits[1].Id);
        _pendingOperationStore.GetExecution(_userId, older.Id)!.Arguments.GetRawText().Should().Be(original);
        await _mediator.DidNotReceive().Send(Arg.Any<Orbit.Application.Habits.Commands.SkipHabitCommand>(), Arg.Any<CancellationToken>());
    }
}
