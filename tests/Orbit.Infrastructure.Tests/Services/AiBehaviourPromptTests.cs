using FluentAssertions;
using MediatR;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Infrastructure.Tests.Services;

public class AiBehaviourPromptTests
{
    [Fact]
    public void ReadWithAnAim_RequiresTheReadAndNoUnrequestedPlanning() =>
        new SuggestBreakdownTool().Description.Should().Contain("When a read request also states an aim, answer only the requested read. An aim alone does not request a write or suggest_breakdown.");

    [Fact]
    public void RestartPreview_RequiresFreshDueStateEvenWithACompleteAccountIndex() =>
        new BulkRescheduleHabitsTool(Substitute.For<IMediator>()).Description
            .Should().Contain("Before every fresh restart proposal, call query_habits in this turn even when the account index already contains the habit IDs. The index does not establish which occurrences remain due or overdue; build items only from the complete fresh query result.");
}
