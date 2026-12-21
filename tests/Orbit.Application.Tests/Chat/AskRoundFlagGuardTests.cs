using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Orbit.Application.Chat.Commands;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// Class <c>stale-round-ask-flag</c> (thomasluizon/orbit-tickets#2750): a plain bool of the turn that one round sets and a later
/// round reads as a guard lets the first ask switch off the guard of a different ask. An ask guard is keyed by the ask it
/// refused (<see cref="AskRefusalLedger"/>, <c>AskedRecords</c>, <c>AskNeededRefused</c>).
/// </summary>
public sealed class AskRoundFlagGuardTests
{
    private static readonly Dictionary<string, string> TurnFacts = new()
    {
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.RefusedDeleteCount)] =
            "set by a refused change list, never by an ask; a fact about the whole turn, never read as a guard of a later ask",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.MissingActionReturned)] =
            "set by a change list that lacks an action, never by an ask; a fact about the whole turn, never read as a guard of a later ask",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.MissingRecordsRefused)] =
            "set by the check of a change list against the habits that the message names, never by an ask; the named set comes from the message of the turn",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.DailyWordRefused)] =
            "set by the check of a create against the closing word of the message, never by an ask; the message is a fact of the whole turn",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.ChangesNotPrepared)] =
            "rewritten by each change list (the next list resets it), never set by an ask; a fact about the last list",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.ServerFailedWrite)] =
            "rewritten by each change list (the next list resets it), never set by an ask; a fact about the last list",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.HasMutationContext)] =
            "set when the account habits load for a write, and reset by a restart; a cache flag, never set by an ask",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.RequestNotPrepared)] =
            "set when the turn ends on a failed write, never by an ask; a fact about the whole turn",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.RequiresCreationProposal)] =
            "set by deferred creations and cleared by the creation reads, never by an ask; a fact about the whole turn",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.CanRetryAsk)] =
            "belongs to the old ask path (Ask.cs, out of scope of thomasluizon/orbit-tickets#2750); the change-plan path never reads it",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.HasSuccessfulSelectionRead)] =
            "set by a successful query_habits read, never by an ask; a fact about what the turn has read",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.HasSuccessfulAccountRead)] =
            "set by a successful account read, never by an ask; a fact about what the turn has read",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.HasBudgetRecovery)] =
            "set when the turn recovers a committed write, never by an ask; a fact about the whole turn",
        [nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.IsPreviewDiscussion)] =
            "set by revise_pending_changes inspection, never by an ask; a fact about the whole turn"
    };

    [Fact]
    public void ToolExecutionAccumulator_HoldsNoPlainSettableBoolOutsideTheAllowlist()
    {
        var plain = SettableBools().Select(property => property.Name).Order().ToArray();

        plain.Except(TurnFacts.Keys).Should().BeEmpty(
            "stale-round-ask-flag: a plain bool of the turn that one round sets and a later round reads lets one refused ask switch off the guard of another ask. "
            + "Key the state by the ask it refused (AskRefusalLedger, AskedRecords, AskNeededRefused), or add the property to the allowlist of this test with the reason that it is a fact about the whole turn, never read as a guard of a later ask");
        TurnFacts.Keys.Except(plain).Should().BeEmpty("an allowlist entry of a bool that no longer exists is dead, so delete it");
    }

    [Fact]
    public void ToolExecutionAccumulator_AskGuardsAreKeyedByTheAskTheyRefused()
    {
        var accumulator = typeof(ProcessUserChatCommandHandler.ToolExecutionAccumulator);

        accumulator.GetProperty(nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.AskRefusals))!.PropertyType.Should().Be(typeof(AskRefusalLedger));
        accumulator.GetProperty(nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.AskedRecords))!.PropertyType.Should().Be(typeof(HashSet<Guid>));
        accumulator.GetProperty(nameof(ProcessUserChatCommandHandler.ToolExecutionAccumulator.AskNeededRefused))!.PropertyType.Should().Be(typeof(HashSet<Guid>));
    }

    private static IEnumerable<PropertyInfo> SettableBools() =>
        typeof(ProcessUserChatCommandHandler.ToolExecutionAccumulator)
            .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(property => property.PropertyType == typeof(bool) && property.SetMethod is { } setter
                && !setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)));
}
