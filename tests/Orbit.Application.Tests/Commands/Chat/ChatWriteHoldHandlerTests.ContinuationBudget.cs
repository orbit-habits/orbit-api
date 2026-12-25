using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Application.Tests.Chat;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;
using System.Linq.Expressions;
using System.Text.Json;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuationBudget_CompleteHeldIcons_ApprovalAppliesTheExactValues(bool stream)
    {
        var habits = await SetupContinuationIconsAsync();
        var before = HabitSnapshot(habits);
        var held = new List<AgentExecuteOperationResponse>();
        var events = new List<ChatStreamEvent>();

        var result = await CreateHandler(HoldReplayWrites(held), ContinuationQuota()).Handle(new ProcessUserChatCommand(
            _userId, "Put an icon in all my habits", CorrelationId: "continuation-budget",
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true, SupportsParts: true,
                SupportsToolSteps: true), EvalTraceRequested: true,
            StreamSink: stream ? item => { events.Add(item); return Task.CompletedTask; }
        : null), default);

        var produced = held.Should().ContainSingle().Which.PendingOperation!;
        produced.Items.Should().HaveCount(174);
        result.IsSuccess.Should().BeTrue(result.Error);
        result.Value.CorrelationId.Should().Be("continuation-budget");
        result.Value.Actions.Should().BeEmpty();
        result.Value.PendingOperations.Should().ContainSingle().Which.Should().BeEquivalentTo(produced);
        produced.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(habits.Select(habit => habit.Id));
        produced.Items.Should().AllSatisfy(item => item.Fields.Should().ContainSingle().Which.NewValue.Should().Be("📚"));
        result.Value.EvalTrace!.ToolCalls.Should().ContainSingle();
        HabitSnapshot(await _dbContext.Habits.AsNoTracking().OrderBy(habit => habit.Title).ToArrayAsync()).Should().Be(before);
        _user.GetAiMessagesUsedToday(Today).Should().Be(1);
        events.Should().NotContain(item => item.Type == "step", "a change that waits did not run");
        var approved = await ApproveAsync(produced.Id);
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        var readback = await _dbContext.Habits.AsNoTracking().ToArrayAsync();
        readback.Should().HaveCount(174).And.OnlyContain(habit => habit.Emoji == "📚"
            && habit.Description == "Keep this description" && habit.NextDueDate == Today);
        await _emojiInference.Received(7).InferAsync(_userId,
            Arg.Any<IReadOnlyList<HabitEmojiInferenceInput>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("consumed")]
    [InlineData("confirmed")]
    [InlineData("cancelled")]
    [InlineData("other_user")]
    [InlineData("superseded")]
    [InlineData("unbound")]
    [InlineData("wrong_operation")]
    [InlineData("old_schema")]
    public async Task ContinuationBudget_InvalidatedPreview_DoesNotRecover(string state)
    {
        var habits = await SetupContinuationIconsAsync();
        var before = HabitSnapshot(habits);
        DenyContinuation(() =>
        {
            var entity = _dbContext.PendingAgentOperations.Single();
            switch (state)
            {
                case "expired":
                    _dbContext.Entry(entity).Property(item => item.ExpiresAtUtc).CurrentValue = DateTime.UtcNow.AddMinutes(-1);
                    break;
                case "consumed": entity.MarkConsumed(); break;
                case "confirmed": _pendingOperationStore.Confirm(_userId, entity.Id).Should().NotBeNull(); break;
                case "cancelled": _pendingOperationStore.Cancel(_userId, entity.Id, entity.OperationFingerprint).Should().BeTrue(); break;
                case "other_user": _dbContext.Entry(entity).Property(item => item.UserId).CurrentValue = Guid.NewGuid(); break;
                case "superseded":
                    _pendingOperationStore.Revise(_userId, entity.Id, entity.OperationFingerprint,
                        entity.ArgumentsJson, entity.OperationFingerprint, "replacement-preview").Should().BeTrue();
                    break;
                case "unbound": _dbContext.Entry(entity).Property(item => item.PreviewFingerprint).CurrentValue = null; break;
                case "wrong_operation": _dbContext.Entry(entity).Property(item => item.OperationId).CurrentValue = "update_habit"; break;
                case "old_schema": _dbContext.Entry(entity).Property(item => item.ArgumentSchemaVersion).CurrentValue = 0; break;
            }
            _dbContext.SaveChanges();
        });

        var result = await CreateHandler().Handle(new ProcessUserChatCommand(_userId, "Put icons in all habits",
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true)), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(AiBudgetExceededException.Error.Code);
        HabitSnapshot(habits).Should().Be(before);
        await AssertOneBudgetContinuationAsync();
    }

    [Fact]
    public async Task ContinuationBudget_FabricatedPendingId_DoesNotRecover()
    {
        await SetupContinuationIconsAsync();
        var executor = Substitute.For<IAgentOperationExecutor>();
        executor.ExecuteAsync(Arg.Any<AgentExecuteOperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var produced = await _executor.ExecuteAsync(call.Arg<AgentExecuteOperationRequest>(), call.Arg<CancellationToken>());
                return produced with { PendingOperation = produced.PendingOperation! with { Id = Guid.NewGuid() } };
            });
        DenyContinuation();

        var result = await CreateHandler(executor).Handle(new ProcessUserChatCommand(_userId, "Put icons in all habits"), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(AiBudgetExceededException.Error.Code);
        await AssertOneBudgetContinuationAsync();
    }

    [Theory]
    [InlineData("Connection lost")]
    [InlineData("AI_DAILY_BUDGET_EXCEEDED")]
    public async Task ContinuationBudget_AFailureAfterThePreview_ClosesThePreviewThatNobodySaw(string message)
    {
        var habits = await SetupContinuationIconsAsync();
        var before = HabitSnapshot(habits);
        var held = new List<AgentExecuteOperationResponse>();
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<AiResponse>(message));

        var result = await CreateHandler(HoldReplayWrites(held)).Handle(new ProcessUserChatCommand(_userId, "Put icons in all habits"), default);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(message);
        _pendingOperationStore.IsAwaitingConfirmation(_userId, held.Should().ContainSingle().Which.PendingOperation!.Id).Should().BeFalse();
        HabitSnapshot(habits).Should().Be(before);
        await AssertOneBudgetContinuationAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuationBudget_CancelledContinuation_DoesNotRecoverOrEmitAgain(bool throwsCancellation)
    {
        await SetupContinuationIconsAsync();
        using var caller = new CancellationTokenSource();
        var events = new List<ChatStreamEvent>();
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                caller.Cancel();
                if (throwsCancellation)
                    throw new OperationCanceledException(call.ArgAt<CancellationToken>(5));
                return Result.Failure<AiResponse>(AiBudgetExceededException.Error);
            });
        var handler = CreateHandler();
        var action = () => handler.Handle(new ProcessUserChatCommand(_userId, "Put icons in all habits",
            ClientContext: new AgentClientContext(SupportsPendingOperationChanges: true, SupportsToolSteps: true),
            StreamSink: item =>
            {
                caller.Token.ThrowIfCancellationRequested();
                events.Add(item);
                return Task.CompletedTask;
            }), caller.Token);

        if (throwsCancellation) await action.Should().ThrowAsync<OperationCanceledException>();
        else (await action()).IsFailure.Should().BeTrue("the budget error reaches the caller, and nothing recovers the turn");
        events.Should().NotContain(item => item.Type == "final");
        await AssertOneBudgetContinuationAsync();
    }

    [Fact]
    public async Task ContinuationBudget_PersistenceFailure_DoesNotReturnSuccessfulOutcome()
    {
        await SetupContinuationIconsAsync();
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("synthetic persistence failure"));
        var handler = CreateHandler();

        var action = () => handler.Handle(new ProcessUserChatCommand(_userId, "Put icons in all habits"), default);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("synthetic persistence failure");
        await AssertOneBudgetContinuationAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuationBudget_FailedInference_LeavesTheFailedCancelledPreparation(bool budget)
    {
        var habits = await SetupContinuationIconsAsync();
        _emojiInference.InferAsync(_userId, Arg.Any<IReadOnlyList<HabitEmojiInferenceInput>>(), Arg.Any<CancellationToken>())
            .Returns(budget ? Result.Failure<IReadOnlyDictionary<Guid, string>>(AiBudgetExceededException.Error)
                : Result.Success<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>()));

        var result = await CreateHandler().Handle(new ProcessUserChatCommand(_userId, "Put icons in all habits"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        SentOutputs().Should().ContainSingle().Which.Error().Should().Be(budget ? AiBudgetExceededException.Error.Code : "preview_unavailable");
        result.Value.Actions.Should().BeEmpty();
        result.Value.PendingOperations.Should().BeEmpty();
        result.Value.AiMessage.Should().Be(ModelAnswer);
        _dbContext.PendingAgentOperations.Should().ContainSingle().Which.ConsumedAtUtc.Should().NotBeNull();
        habits.Should().OnlyContain(habit => habit.Emoji == null);
    }

    [Fact]
    public async Task ContinuationBudget_AFailureAfterAnApprovedWrite_KeepsTheWriteAndSavesItsResult()
    {
        _habitRepo.AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>())
            .Returns(async call => { await _dbContext.Habits.AddAsync(call.Arg<Habit>(), call.Arg<CancellationToken>()); });
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(call => _dbContext.SaveChangesAsync(call.Arg<CancellationToken>()));
        var arguments = JsonSerializer.SerializeToElement(new { habits = new[] { new { title = "New habit", frequency_unit = "Day" } } });
        var proposal = await _executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, "bulk_create_habits",
            arguments, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, IncludeChangePreview: true));
        var prepared = _pendingOperationStore.GetExecution(_userId, proposal.PendingOperation!.Id)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, proposal.PendingOperation.Id)!;
        ScriptToolCall(prepared.Arguments.GetRawText(), "bulk_create_habits");
        DenyContinuation(() => _dbContext.Habits.AsNoTracking().Count(habit => habit.Title == "New habit").Should().Be(1));

        var result = await CreateHandler(payGate: ContinuationQuota()).Handle(new ProcessUserChatCommand(
            _userId, "Apply the approved habit", ConfirmationToken: confirmation.ConfirmationToken), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(AiBudgetExceededException.Error.Code);
        _dbContext.Habits.AsNoTracking().Count(habit => habit.Title == "New habit").Should().Be(1);
        await AssertOneBudgetContinuationAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(174)]
    public async Task ContinuationBudget_BulkResult_PreservesPartialCounts(int appliedCount)
    {
        var habits = await SetupContinuationIconsAsync();
        var proposal = await _executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, "bulk_update_habit_emojis",
            JsonSerializer.SerializeToElement(new { filter = new { all = true } }), AgentExecutionSurface.Chat, AgentAuthMethod.Jwt));
        var prepared = _pendingOperationStore.GetExecution(_userId, proposal.PendingOperation!.Id)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, proposal.PendingOperation.Id)!;
        var writableIds = habits.Take(appliedCount).Select(habit => habit.Id).ToHashSet();
        _habitRepo.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile())
                .Where(habit => writableIds.Contains(habit.Id)).ToList());
        ScriptToolCall(prepared.Arguments.GetRawText(), "bulk_update_habit_emojis");
        var outcomes = new List<AgentExecuteOperationResponse>();

        var result = await CreateHandler(HoldReplayWrites(outcomes), ContinuationQuota()).Handle(new ProcessUserChatCommand(
            _userId, "Apply the approved icons", ConfirmationToken: confirmation.ConfirmationToken), default);

        var produced = outcomes.Should().ContainSingle().Which.Operation;
        produced.Status.Should().Be(AgentOperationStatus.Succeeded);
        var payload = JsonSerializer.SerializeToElement(produced.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(appliedCount);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(174 - appliedCount);
        payload.GetProperty("partial").GetBoolean().Should().Be(appliedCount < 174);
        result.IsSuccess.Should().BeTrue(result.Error);
        SentOutputs().Should().ContainSingle().Which.Status().Should().Be("saved");
        result.Value.Actions.Should().ContainSingle(item => item.Type == "BulkUpdateHabitEmojis")
            .Which.Params.Should().BeEquivalentTo(new ToolResultMessageParams(Count: appliedCount,
                TotalCount: 174, SkippedCount: 174 - appliedCount, Partial: appliedCount < 174));
        result.Value.PendingOperations.Should().BeEmpty();
        _user.GetAiMessagesUsedToday(Today).Should().Be(1);
        await _emojiInference.Received(7).InferAsync(_userId,
            Arg.Any<IReadOnlyList<HabitEmojiInferenceInput>>(), Arg.Any<CancellationToken>());
    }

    private async Task<Habit[]> SetupContinuationIconsAsync()
    {
        var habits = Enumerable.Range(1, 174).Select(index => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            _userId, $"Habit {index:D3}", FrequencyUnit.Day, 1, Today, Description: "Keep this description")).Value).ToArray();
        _dbContext.Habits.AddRange(habits);
        await _dbContext.SaveChangesAsync();
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _unitOfWork.PassThroughTransactions<int>();
        _emojiInference.InferAsync(_userId, Arg.Any<IReadOnlyList<HabitEmojiInferenceInput>>(), Arg.Any<CancellationToken>())
            .Returns(call => Result.Success<IReadOnlyDictionary<Guid, string>>(call.ArgAt<IReadOnlyList<HabitEmojiInferenceInput>>(1)
                .ToDictionary(input => input.HabitId, _ => "📚")));
        _featureFlagService.GetEnabledKeysForUserAsync(_userId, Arg.Any<CancellationToken>())
            .Returns(new[] { FeatureFlagKeys.AiEvalTrace });
        ScriptToolCall("""{"filter":{"all":true},"emoji_mode":"infer"}""", "bulk_update_habit_emojis");
        return habits;
    }

    private IPayGateService ContinuationQuota()
    {
        var config = Substitute.For<IAppConfigService>();
        config.GetAsync(AppConfigKeys.FreeAiMessagesPerDay, AppConstants.DefaultFreeAiMessages, Arg.Any<CancellationToken>()).Returns(5);
        config.GetAsync(AppConfigKeys.ProAiMessagesPerWeek, AppConstants.DefaultProAiMessages, Arg.Any<CancellationToken>()).Returns(250);
        _userRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<User, bool>>>(),
            Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(), Arg.Any<CancellationToken>()).Returns(_user);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(call => _dbContext.SaveChangesAsync(call.Arg<CancellationToken>()));
        return new PayGateService(_habitRepo, _userRepo, config, _userDateService, Substitute.For<IFeatureFlagService>());
    }

    private void DenyContinuation(Action? beforeDenial = null) =>
        _aiIntentService.ContinueAsync(Arg.Any<AiConversationContext>(), Arg.Any<IReadOnlyList<AiToolOutput>>(),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                beforeDenial?.Invoke();
                return Result.Failure<AiResponse>(AiBudgetExceededException.Error);
            });

    private async Task AssertOneBudgetContinuationAsync()
    {
        await _aiIntentService.ReceivedWithAnyArgs(1).SendWithToolsAsync(default!, default, default);
        await _aiIntentService.ReceivedWithAnyArgs(1).ContinueAsync(default!, default!, default, default, default, default);
    }

    private static string HabitSnapshot(IEnumerable<Habit> habits) => JsonSerializer.Serialize(habits.OrderBy(habit => habit.Title));
}
