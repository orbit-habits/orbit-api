using FluentAssertions;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat.Loop;

public class LooseTasksTests
{
    [Fact]
    public void Icons_DoesNotAskToChangeAnExistingChild()
    {
        var group = Guid.NewGuid();
        var moved = Guid.NewGuid();
        var existing = Guid.NewGuid();
        var field = new PendingOperationChange(moved, "Moved", "emoji", null, "💡", "string");
        PendingOperationItem[] items =
        [
            new("group", group, "Group", [], "", SubItems:
            [
                new(existing, "Already inside", PendingOperationSubItemStates.Stays),
                new(moved, "Moved", PendingOperationSubItemStates.Moves),
            ]),
            new("moved", moved, "Moved", [field], ""),
        ];
        var preview = new PendingAgentOperation(Guid.NewGuid(), "group", "Group", "", AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow, Items: items);
        var waiting = new[] { new WaitingChange(preview, "group", "fingerprint") };

        LooseTasks.WithNoIcon(waiting, new ShortIds()).Should().BeNull();
    }
}
