using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private static JsonElement GateEightCapture(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "GateEight", name + ".json")));
        return document.RootElement.Clone();
    }

    private void ReplayGateEightAvoid(string language, int repeat)
    {
        ParentAccount(language);
        UseParentHabits([]);
        _userDateService.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(GateSevenToday);
        _featureFlagService.GetEnabledKeysForUserAsync(_userId, Arg.Any<CancellationToken>())
            .Returns([Orbit.Application.Common.FeatureFlagKeys.AiBlockFirst]);
        var calls = GateEightCapture($"composition-avoid-form-{language}-r{repeat}")
            .GetProperty("toolCalls").EnumerateArray().Select((call, index) => new AiToolCall(
                call.GetProperty("name").GetString()!, "gate_eight_" + index,
                call.GetProperty("arguments").Clone())).ToArray();
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { ToolCalls = calls, ConversationContext = new() }));
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse()));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task GateEight_RejectedAvoidCanRecoverUsingCapturedDailyCall(string language)
    {
        ReplayGateEightAvoid(language, 1);
        var corrected = GateEightCapture($"composition-avoid-form-{language}-r2").GetProperty("toolCalls")[0];
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Any<IReadOnlyList<AiToolCallResult>>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls = [new(corrected.GetProperty("name").GetString()!, "corrected", corrected.GetProperty("arguments").Clone())],
                ConversationContext = new()
            }));

        var result = await CreateHandler().Handle(new(_userId, language == "en" ? "I want to stop smoking" : "quero parar de fumar",
            ClientContext: new(SupportsParts: true, SupportsPendingOperationChanges: true, Locale: language)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        var item = result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().ContainSingle().Which;
        item.Fields.Should().Contain(field => field.Field == "frequency_unit" && field.NewValue == "Day");
        item.Fields.Should().Contain(field => field.Field == "frequency_quantity" && field.NewValue == "1");
        await _aiIntentService.Received(1).ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
            Arg.Is<IReadOnlyList<AiToolCallResult>>(results => results.Count == 1 && !results[0].Success
                && JsonSerializer.Serialize(results[0].Payload, (JsonSerializerOptions?)null).Contains("Correct the validation error")),
            Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>());
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void GateEight_TypedAvoidGuardPreservesExplicitCadenceAndTemporaryTasks()
    {
        var arguments = JsonSerializer.SerializeToElement(new
        {
            habits = new object[]
            {
                new { title = "Drinking soda", is_bad_habit = true, frequency_unit = "Week", frequency_quantity = 2, is_flexible = true },
                new { title = "Stop multivitamins", is_bad_habit = false, frequency_unit = "OneTime", due_date = "2026-10-27" }
            }
        });
        new HabitProposalValidator().Validate(new HabitProposal(string.Empty, arguments)).IsValid.Should().BeTrue();
        Habit.Create(new HabitCreateParams(HabitSchedule.General, _userId, "Smoking", null, null,
            GateSevenToday, IsBadHabit: true)).ErrorCode.Should().Be(DomainErrors.GeneralHabitIsBadHabit.Code);
    }
}
