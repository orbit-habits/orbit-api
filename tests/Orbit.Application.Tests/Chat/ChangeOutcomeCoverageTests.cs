using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using static Orbit.Application.Chat.Commands.ProcessUserChatCommandHandler;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// The change list reads what a write call means from <see cref="ChangeMeaning"/> alone (thomasluizon/orbit-tickets#2909). The
/// compiler refuses a <see cref="ToolCallOutcome"/> that states none, and these tests refuse a meaning that the list does not state.
/// </summary>
public sealed class ChangeOutcomeCoverageTests
{
    private static readonly AiToolCall Call = new("bulk_log_habits", "call-1", JsonSerializer.SerializeToElement(new { }));

    private static readonly PendingAgentOperation Preview = new(Guid.NewGuid(), "habits.write", "Log", "Log", AgentRiskClass.Low,
        AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10));

    private static readonly IReadOnlyDictionary<ChangeMeaning, (bool HasPreview, bool HasError)> Expected =
        new Dictionary<ChangeMeaning, (bool, bool)>
        {
            [ChangeMeaning.HoldsPreview] = (true, false),
            [ChangeMeaning.NeedsNoChange] = (false, false),
            [ChangeMeaning.IsError] = (false, true)
        };

    public static TheoryData<string> Meanings => [.. Enum.GetNames<ChangeMeaning>()];

    [Theory]
    [MemberData(nameof(Meanings))]
    public void ChangeResultOf_StatesTheResultOfEachMeaning(string name)
    {
        var meaning = Enum.Parse<ChangeMeaning>(name);
        Expected.Should().ContainKey(meaning, "a new meaning needs a row that states its change result");
        var outcome = new ToolCallOutcome(new AiToolCallResult(Call.Name, Call.Id, true, null, null, null), null, null, null,
            meaning == ChangeMeaning.HoldsPreview ? Preview : null, meaning);

        var result = ChangeResultOf(Call, outcome);

        (result.Preview is not null).Should().Be(Expected[meaning].HasPreview);
        (result.Error is not null).Should().Be(Expected[meaning].HasError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangeResultOf_IgnoresTheSuccessFlagOfTheToolResult(bool success)
    {
        var outcome = new ToolCallOutcome(new AiToolCallResult(Call.Name, Call.Id, success, null, null, null), null, null, null, null,
            ChangeMeaning.IsError);

        ChangeResultOf(Call, outcome).Error.Should().NotBeNull("a success with no preview is an error unless the outcome needs no change");
    }

    [Fact]
    public void ChangeResultOf_ReturnsTheTypedErrorOfTheOutcome()
    {
        var typed = new ChangeError(Call.Id, "habit_ids", ChangeListCompiler.RecordNotFound, "No habit matches \"Zumba\".");
        var outcome = new ToolCallOutcome(new AiToolCallResult(Call.Name, Call.Id, true, null, null, null), null, null, null, null,
            ChangeMeaning.IsError, TypedError: typed);

        ChangeResultOf(Call, outcome).Error.Should().Be(typed);
    }

    [Fact]
    public void ToolCallOutcome_GivesTheMeaningNoDefaultValue()
    {
        var constructor = typeof(ToolCallOutcome).GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(item => item.GetParameters().Any(parameter => parameter.ParameterType == typeof(ChangeMeaning))).ToArray();

        constructor.Should().HaveCount(1);
        var parameter = constructor[0].GetParameters().Single(item => item.ParameterType == typeof(ChangeMeaning));
        parameter.HasDefaultValue.Should().BeFalse("a construction that states no meaning must not compile");
        parameter.ParameterType.Should().Be(typeof(ChangeMeaning), "the parameter is not nullable");
    }
}
