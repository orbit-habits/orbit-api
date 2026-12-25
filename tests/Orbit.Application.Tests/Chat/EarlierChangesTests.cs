using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public class EarlierChangesTests
{
    private static PendingAgentOperationPreview Change(string title, string outcome) => new(
        new PendingAgentOperation(Guid.NewGuid(), "habits.write", "Write Habits", title, AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow), outcome, 1,
        JsonSerializer.SerializeToElement(new { title }));

    private static string[] Lines(params PendingAgentOperationPreview[] changes) =>
        [.. ProcessUserChatCommandHandler.EarlierChanges(changes, new LoopTurn(new ShortIds())).Select(change => change.Line)];

    [Fact]
    public void AChangeThatNamesItsItemOnlyByID_SaysTheNameOfTheItem()
    {
        var change = Change("Read", "approved");
        PendingAgentOperationPreview With(object arguments, params string[] names) => change with
        {
            Proposal = change.Proposal with { Items = [.. names.Select(name => new PendingOperationItem("item", null, name, [], "state"))] },
            CurrentArguments = JsonSerializer.SerializeToElement(arguments)
        };

        Lines(With(new { due_time = "15:00" }, "Call the electrician"))[0].Should().Contain("Write Habits (Call the electrician) {\"due_time\":\"15:00\"}");
        Lines(With(new { title = "Rent" }, "Rent"))[0].Should().Contain("Write Habits {\"title\":\"Rent\"}");
    }

    [Fact]
    public void NoEarlierChange_AddsNoText() =>
        ProcessUserChatCommandHandler.EarlierChanges([], new LoopTurn(new ShortIds())).Should().BeEmpty();

    [Fact]
    public void EveryChange_KeepsItsOrderAndSaysItsOutcome()
    {
        var lines = Lines(Change("Rent", "approved"), Change("Gym", "rejected"), Change("Read", "expired"), Change("Run", "pending"));

        lines.Should().HaveCount(4);
        lines[0].Should().Contain("approved and saved").And.Contain("Rent");
        lines[1].Should().Contain("refused by the person").And.Contain("Gym");
        lines[2].Should().Contain("too old, not saved").And.Contain("Read");
        lines[3].Should().Contain("still waits for the approval").And.Contain("Run");
        ProcessUserChatCommandHandler.EarlierChanges([Change("Rent", "approved"), Change("Run", "pending"), Change("Gym", "edited")], new LoopTurn(new ShortIds()))
            .Select(change => change.Waits).Should().Equal(false, true, true);
    }
}
