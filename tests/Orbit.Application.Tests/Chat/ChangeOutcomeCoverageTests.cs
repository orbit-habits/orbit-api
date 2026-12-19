using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Common;
using Orbit.Domain.Models;
using Handler = Orbit.Application.Chat.Commands.ProcessUserChatCommandHandler;

namespace Orbit.Application.Tests.Chat;

/// <summary>Each value of <c>ChangeListMeaning</c> has one stated change result, and no outcome can leave the value out.</summary>
public sealed class ChangeOutcomeCoverageTests
{
    private static readonly Dictionary<string, (bool Preview, string? Code)> Rows = new(StringComparer.Ordinal)
    {
        ["HoldsPreview"] = (true, null),
        ["NeedsNoChange"] = (false, null),
        ["Error"] = (false, ChangeListCompiler.InvalidArguments)
    };

    public static TheoryData<string> Meanings => [.. Enum.GetNames<Handler.ChangeListMeaning>()];

    [Theory]
    [MemberData(nameof(Meanings))]
    public void ChangeResultOf_EachMeaning_HasItsStatedResult(string name)
    {
        Rows.Should().ContainKey(name, "a new meaning states its change result here");
        var meaning = Enum.Parse<Handler.ChangeListMeaning>(name);
        var preview = meaning == Handler.ChangeListMeaning.HoldsPreview
            ? new PendingAgentOperation(Guid.NewGuid(), "habits.write", "Update", "Update",
                AgentRiskClass.Low, AgentConfirmationRequirement.None, DateTime.MaxValue)
            : null;
        var call = new AiToolCall("bulk_update_habits", "call", JsonSerializer.SerializeToElement(new { }));
        var outcome = new Handler.ToolCallOutcome(new AiToolCallResult(call.Name, call.Id, true, null, null, null),
            null, null, null, preview, meaning);

        var result = Handler.ChangeResultOf(call, outcome);

        (result.Preview, result.Error?.Code).Should().Be((preview, Rows[name].Code));
        (result.Preview is not null).Should().Be(Rows[name].Preview);
    }

    [Fact]
    public void ToolCallOutcome_TheMeaning_HasNoDefaultValue()
    {
        var meaning = typeof(Handler.ToolCallOutcome).GetConstructors().Single().GetParameters()
            .Single(parameter => parameter.ParameterType == typeof(Handler.ChangeListMeaning));

        meaning.HasDefaultValue.Should().BeFalse("each construction states what it means for a change list");
    }
}
