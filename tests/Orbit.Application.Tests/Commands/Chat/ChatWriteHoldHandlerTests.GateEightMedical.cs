using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using System.Text.Json;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Theory]
    [InlineData("en", 1)]
    [InlineData("en", 2)]
    [InlineData("en", 3)]
    [InlineData("pt-BR", 1)]
    [InlineData("pt-BR", 2)]
    [InlineData("pt-BR", 3)]
    public async Task GateEight_CapturedMedicalArgumentsRemainVisibleWithoutServerRewriting(string language, int repeat)
    {
        ParentAccount(language);
        UseParentHabits([]);
        _userDateService.GetUserTodayAsync(_userId, Arg.Any<CancellationToken>()).Returns(GateSevenToday);
        _featureFlagService.GetEnabledKeysForUserAsync(_userId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiBlockFirst]);
        var captured = GateEightCapture($"composition-medical-batch-{language}-r{repeat}")
            .GetProperty("toolCalls")[0];
        _aiIntentService.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse
            {
                ToolCalls = [new(captured.GetProperty("name").GetString()!, "medical", captured.GetProperty("arguments").Clone())],
                ConversationContext = new()
            }));

        var result = await CreateHandler().Handle(new(_userId, language == "en"
            ? HabitProposalValidatorTests.EnglishExamMessage : HabitProposalValidatorTests.PortugueseExamMessage,
            ClientContext: new(SupportsParts: true, SupportsPendingOperationChanges: true, Locale: language)), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.AiMessage.Should().Be(ModelAnswer);
        result.Value.Parts.Should().Equal(new ChatTextPart(ModelAnswer));
        var pending = result.Value.PendingOperations.Should().ContainSingle().Which;
        pending.Items.Should().HaveCount(5);
        var arguments = _pendingOperationStore.GetExecution(_userId, pending.Id)!.Arguments.GetProperty("habits");
        var original = captured.GetProperty("arguments").GetProperty("habits");
        for (var index = 0; index < original.GetArrayLength(); index++)
        {
            var item = pending.Items![index];
            foreach (var field in original[index].EnumerateObject().Where(field => field.Value.ValueKind != JsonValueKind.Null
                && field.Name is "title" or "due_date" or "end_date" or "due_time" or "due_end_time"
                    or "frequency_unit" or "frequency_quantity" or "is_bad_habit"))
            {
                arguments[index].TryGetProperty(field.Name, out var value).Should().BeTrue(field.Name);
                JsonElement.DeepEquals(value, field.Value).Should().BeTrue(field.Name);
                var display = field.Value.ValueKind == JsonValueKind.True ? "true"
                    : field.Value.ValueKind == JsonValueKind.False ? "false" : field.Value.ToString();
                item.Fields.Should().Contain(change => change.Field == field.Name && change.NewValue == display);
            }
        }
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }
}
