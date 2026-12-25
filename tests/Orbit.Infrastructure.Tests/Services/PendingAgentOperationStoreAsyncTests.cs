using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>A chat proposal must not hold a server thread while the database answers, from the first card to the approval.</summary>
public class PendingAgentOperationStoreAsyncTests
{
    private const string Operation = "create_habit";
    private const string Arguments = "{\"title\":\"Reservation\",\"due_date\":\"2026-12-31\"}";
    private static readonly string Fingerprint = AgentOperationFingerprint.Compute(Operation, Arguments);

    [Fact]
    public async Task EachStepOfAProposal_LeavesTheThreadFreeWhileTheDatabaseAnswers()
    {
        var blocking = new BlockingCommands();
        using var database = new SqliteOrbitDbContextFactory(blocking);
        var db = database.Context;
        var user = User.Create("Person", "async-proposal@example.test").Value;
        user.GrantLifetimePro();
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.ResolveForUserAsync(user.Id, Arg.Any<CancellationToken>()).Returns([new(FeatureFlagKeys.AiConversationRecording, true, null)]);
        var catalog = new AgentCatalogService();
        var store = new PendingAgentOperationStore(db, Options.Create(new AgentPlatformSettings()), flags);
        var policy = new AgentPolicyEvaluator(db, catalog, store, Substitute.For<IAgentStepUpAuthorizationBridge>(), flags);
        var capability = catalog.GetCapabilityByChatTool(Operation)! with { ConfirmationRequirement = AgentConfirmationRequirement.FreshConfirmation };
        var conversation = new PendingOperationConversation(Guid.NewGuid(), DateTime.UtcNow, usesServerHistory: true);
        blocking.Commands.Clear();

        var proposal = await store.CreateAsync(user.Id, capability, Operation, Arguments, "Reservation", Fingerprint, AgentExecutionSurface.Chat, conversation);
        await RecordTurnAsync(db, user.Id, conversation, proposal.Id);
        (await store.ReviseAsync(user.Id, proposal.Id, Fingerprint, Arguments, Fingerprint, "preview")).Should().BeTrue();
        var earlier = (await store.GetRevisionAsync(user.Id, proposal.Id))!;
        (await store.ReviseAsync(user.Id, proposal.Id, Fingerprint, Arguments, Fingerprint, "second")).Should().BeTrue();
        (await store.RestoreAsync(user.Id, proposal.Id, Fingerprint, earlier)).Should().BeTrue();
        (await store.IsAwaitingConfirmationAsync(user.Id, proposal.Id)).Should().BeTrue();
        (await store.GetPendingHabitCreationsAsync(user.Id)).Should().ContainSingle();
        (await store.FindHabitCreationReplacementAsync(user.Id, "Reservation", null)).Should().Equal(proposal.Id);
        (await store.GetExecutionAsync(user.Id, proposal.Id)).Should().NotBeNull();
        (await store.GetExecutionsAsync(user.Id, [proposal.Id])).Should().ContainKey(proposal.Id);
        var confirmation = (await store.ConfirmAsync(user.Id, proposal.Id))!;
        (await store.GetConfirmedExecutionAsync(user.Id, capability.Id, Fingerprint, confirmation.ConfirmationToken)).Should().NotBeNull();
        (await store.TryConsumeFreshConfirmationAsync(user.Id, capability.Id, Fingerprint, confirmation.ConfirmationToken, false)).Should().BeTrue();

        (Guid Id, string Fingerprint)[] closed =
            [await AnotherAsync("One"), await AnotherAsync("Two"), await AnotherAsync("Three"), await AnotherAsync("Four")];
        (await store.CancelAsync(user.Id, closed[0].Id, closed[0].Fingerprint)).Should().BeTrue();
        (await store.WithdrawAsync(user.Id, closed[1].Id, closed[1].Fingerprint)).Should().BeTrue();
        (await store.CancelAllAsync(user.Id, [.. closed[2..]])).Should().BeTrue();

        var decision = await policy.EvaluateAsync(new AgentPolicyEvaluationContext(capability.Id, user.Id, AgentExecutionSurface.Chat,
            AgentAuthMethod.Jwt, [], Operation, "Reservation", Fingerprint, Arguments, confirmation.ConfirmationToken,
            ConfirmationRequirementOverride: AgentConfirmationRequirement.FreshConfirmation));
        decision.Status.Should().Be(AgentPolicyDecisionStatus.ConfirmationRequired, "{0}", decision.Reason);

        blocking.Commands.Should().BeEmpty();
        (await db.ConversationTurns.AsNoTracking().SingleAsync()).PreviewOutcomesJson.Should().Contain("approved");

        async Task<(Guid Id, string Fingerprint)> AnotherAsync(string title)
        {
            var arguments = JsonSerializer.Serialize(new { title });
            var fingerprint = AgentOperationFingerprint.Compute(Operation, arguments);
            var pending = await store.CreateAsync(user.Id, capability, Operation, arguments, title, fingerprint, AgentExecutionSurface.Chat);
            return (pending.Id, fingerprint);
        }
    }

    private static async Task RecordTurnAsync(DbContext db, Guid userId, PendingOperationConversation conversation, Guid pendingId)
    {
        var outcome = new ConversationPreviewOutcome(pendingId, "pending", JsonSerializer.SerializeToElement(new { title = "Reservation" }), 1);
        db.Add(ConversationTurn.Create(userId, Guid.NewGuid(), "assistant", conversation.StartedAtUtc, null, "Review", "[]",
            conversationId: conversation.Id, turnOrder: 1, previewOutcomesJson: JsonSerializer.Serialize(new[] { outcome }), modelContextJson: "{}").Value);
        await db.SaveChangesAsync();
    }

    private sealed class BlockingCommands : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Commands.Add(command.CommandText);
            return result;
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Commands.Add(command.CommandText);
            return result;
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Commands.Add(command.CommandText);
            return result;
        }
    }
}
