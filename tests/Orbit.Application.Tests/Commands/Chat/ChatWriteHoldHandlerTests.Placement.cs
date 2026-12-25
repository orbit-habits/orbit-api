using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Fact]
    public async Task Placement_LegacyParentEditCanClearDestination()
    {
        var parents = ParentAccount("en");
        ScriptToolCall(JsonSerializer.Serialize(new
        {
            habits = new[] {
            new { title = "Stretch", parent_habit_id = parents[0].Id, frequency_unit = "Day" }
        }
        }), "bulk_create_habits");
        var held = await CreateHandler().Handle(new(_userId, "Add Stretch to Post Lunch"), default);
        var pending = held.Value.PendingOperations.Should().ContainSingle().Which;

        var revision = await ParentRevisionService().ReviseAsync(_userId, pending.Id,
            new(pending.PreviewFingerprint!, [new(pending.Items!.Single().ItemId,
                JsonSerializer.SerializeToElement(new { parent_habit_id = (Guid?)null }))]), default);

        revision.IsSuccess.Should().BeTrue(revision.Error);
        revision.Preview!.Items!.Single().Placement.Should().BeNull();
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        stored.Arguments.GetProperty("habits")[0].TryGetProperty("placement", out _).Should().BeFalse();
        stored.Arguments.GetProperty("habits")[0].TryGetProperty("parent_habit_id", out _).Should().BeFalse();
    }

    [Fact]
    public async Task PlacementSwitch_CompoundPreviewPreservesSiblingAndApproval()
    {
        var pending = await HoldTwoChangesAsync(new(SupportsPendingOperationPlacement: true));
        var before = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var originalMembers = AccountChangeSet.Read(before.Arguments)!;
        var revision = await ParentRevisionService().ReviseAsync(_userId, pending.Id,
            new(pending.PreviewFingerprint!, pending.Items!.Select(item => new RevisedPendingOperationItem(item.ItemId,
                Placement: item.Placement is not null ? HabitPlacement.SubHabit : null)).ToArray(), new(SupportsPendingOperationPlacement: true)), default);
        revision.IsSuccess.Should().BeTrue(revision.Error);
        var stored = _pendingOperationStore.GetExecution(_userId, pending.Id)!;
        var members = AccountChangeSet.Read(stored.Arguments)!;
        JsonElement.DeepEquals(members.Single(member => member.OperationId == "update_habit").Arguments,
            originalMembers.Single(member => member.OperationId == "update_habit").Arguments).Should().BeTrue();
        var confirmation = _pendingOperationStore.Confirm(_userId, pending.Id)!;
        var applied = await _executor.ExecuteAsync(new(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken, ClientContext: new(SupportsPendingOperationPlacement: true)));
        applied.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, applied.Operation.PolicyReason);
    }
}
