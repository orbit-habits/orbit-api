using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

public record ProcessUserChatCommand(
    Guid UserId,
    string Message,
    byte[]? ImageData = null,
    string? ImageMimeType = null,
    List<ChatHistoryMessage>? History = null,
    AgentClientContext? ClientContext = null,
    string? ConfirmationToken = null,
    AgentAuthMethod AuthMethod = AgentAuthMethod.Jwt,
    IReadOnlyList<string>? GrantedScopes = null,
    bool IsReadOnlyCredential = false,
    string? CorrelationId = null,
    Func<ChatStreamEvent, Task>? StreamSink = null,
    AiBlockAnswer? BlockAnswer = null,
    bool EvalTraceRequested = false,
    Guid? TurnId = null) : IRequest<Result<ChatResponse>>
{
    [JsonIgnore]
    public PendingOperationConversation? PendingOperationConversation { get; init; }
}

public record ChatResponse(
    string? AiMessage,
    IReadOnlyList<ActionResult> Actions,
    IReadOnlyList<AgentOperationResult>? Operations = null,
    IReadOnlyList<PendingAgentOperation>? PendingOperations = null,
    IReadOnlyList<AgentPolicyDenial>? PolicyDenials = null,
    string? CorrelationId = null,
    IReadOnlyList<string>? RelatedSurfaces = null,
    HabitListCard? HabitList = null,
    GoalListCard? GoalList = null,
    MetricsCard? MetricsCard = null,
    PeriodInsightCard? PeriodInsight = null,
    DaySummaryCard? DaySummary = null,
    StreakCard? Streak = null,
    CalendarCard? Calendar = null,
    IReadOnlyList<RecordListCard>? RecordLists = null,
    AccountRowsCard? AccountRows = null,
    IReadOnlyList<string>? FollowUps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ChatResponsePart>? Parts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatEvalTrace? EvalTrace = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ChatFollowUp>? FollowUpContext = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? MessageAllowanceConsumed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiPlan? Plan = null);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ChatTextPart), "text")]
[JsonDerivedType(typeof(ChatBlockPart), "block")]
public abstract record ChatResponsePart;

public sealed record ChatTextPart(string Text) : ChatResponsePart;

public sealed record ChatBlockPart(string Kind, object Block) : ChatResponsePart;

public record ActionResult(
    string Type,
    ActionStatus Status,
    Guid? EntityId = null,
    string? EntityName = null,
    string? Error = null,
    string? Field = null,
    IReadOnlyList<AiAction>? SuggestedSubHabits = null,
    ClarificationRequest? ClarificationRequest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MessageKey = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolResultMessageParams? Params = null);

public enum ActionStatus { Success, Failed, Suggestion, NeedsClarification }

/// <summary>
/// Groups AI-related dependencies to reduce constructor parameter count (S107).
/// </summary>
public record ChatAiDependencies(
    IAiIntentService IntentService,
    AiToolRegistry ToolRegistry,
    IAgentCatalogService CatalogService);

/// <summary>
/// Groups data repository dependencies to reduce constructor parameter count (S107).
/// </summary>
public record ChatDataDependencies(
    IGenericRepository<Habit> HabitRepository,
    IGenericRepository<Goal> GoalRepository,
    IGenericRepository<User> UserRepository,
    IGenericRepository<Tag> TagRepository,
    IFeatureFlagService FeatureFlagService);

/// <summary>
/// Groups workflow services to reduce constructor parameter count (S107).
/// </summary>
public record ChatExecutionDependencies(
    IUserDateService UserDateService,
    IUserStreakService UserStreakService,
    IPayGateService PayGateService,
    IUnitOfWork UnitOfWork,
    IServiceScopeFactory ServiceScopeFactory,
    IAgentOperationExecutor OperationExecutor,
    IGamificationService GamificationService,
    IMediator Mediator,
    IProductAnalytics ProductAnalytics,
    IHabitScheduleLogReader ScheduleLogReader,
    IIssuedAiBlockStore BlockStore,
    IPendingAgentOperationStore PendingOperationStore,
    IPendingOperationChangePreviewer? PendingOperationPreviewer = null,
    TimeSpan? BlockAnswerTimeout = null);

public partial class ProcessUserChatCommandHandler(
    ChatDataDependencies data,
    ChatAiDependencies ai,
    ChatExecutionDependencies execution,
    ILogger<ProcessUserChatCommandHandler> logger,
    IContentModerationService moderation,
    IConversationTurnRecorder? conversationRecorder = null,
    TimeProvider? timeProvider = null, IConversationOfferStore? offerStore = null,
    IFailedTurnRecorder? failedTurns = null, IMemoryCache? cache = null) : IRequestHandler<ProcessUserChatCommand, Result<ChatResponse>>
{

    public async Task<Result<ChatResponse>> Handle(
        ProcessUserChatCommand request,
        CancellationToken cancellationToken)
    {
        using var timer = ChatTurnTimer.Begin(timeProvider ?? TimeProvider.System);
        using var reads = new ChatTurnReadScope(request.UserId,
            await data.UserRepository.GetByIdAsync(request.UserId, cancellationToken));
        ChatEvalTraceCollector? evalTrace = null;
        var recording = new ChatTurnState();
        request = request with
        {
            PendingOperationConversation = request.ClientContext?.ConversationId is { } id && id != Guid.Empty
                ? new PendingOperationConversation(id, recording.CreatedAtUtc) : null,
            StreamSink = request.StreamSink is { } sink ? OneAtATime(sink) : null
        };
        Result<ChatResponse>? response = null;
        try
        {
            if (request.EvalTraceRequested)
            {
                var flags = await ResolveTurnFeatureFlagsAsync(request.UserId, cancellationToken);
                if (flags.Contains(FeatureFlagKeys.AiEvalTrace, StringComparer.Ordinal))
                    evalTrace = new ChatEvalTraceCollector(request.CorrelationId ?? Guid.NewGuid().ToString("N"), ai.ToolRegistry);
            }
            request = await LoadOfferDismissalsAsync(request, cancellationToken);
            var offeredTurn = await PrepareSelectedOfferAsync(request, cancellationToken);
            response = offeredTurn.IsFailure ? offeredTurn.PropagateError<ChatResponse>()
                : await AnswerAsync(offeredTurn.Value, recording, evalTrace, cancellationToken);
            if (response.IsSuccess)
            {
                var negotiated = ChatResponseNegotiation.ForAllowance(response.Value, request.ClientContext,
                    recording.MessageAllowanceConsumed);
                response = Result.Success(negotiated with
                {
                    ConversationId = recording.ServerEnabled && recording.Enabled ? recording.ConversationId : null
                });
            }
        }
        catch (ConversationErasedException)
        {
            evalTrace = null;
            response = Result.Success(await ConversationErasedReplyAsync(request, recording, cancellationToken));
        }
        finally
        {
            if (recording.Failure is { } failure && failedTurns is not null)
                await failedTurns.RecordAsync(failure);
            if (!await RecordConversationAsync(request, recording, response, CancellationToken.None))
            {
                evalTrace = null;
                response = Result.Success(await ConversationErasedReplyAsync(request, recording, cancellationToken));
            }
            var timing = timer.Complete();
            logger.LogDebug("AI turn timing {Phases} total {TotalMilliseconds} ms",
                JsonSerializer.Serialize(timing.Phases, ChatStreamEvent.SerializerOptions), timing.TotalMilliseconds);
        }
        if (response.IsSuccess && response.Value.ConversationId is not null && recording.ConversationId is { } placed)
            response = Result.Success(response.Value with { ConversationId = placed });
        if (response.IsSuccess)
            response = Result.Success(await SameTitleDetailWriter.WriteAsync(response.Value, request.ClientContext,
                reads.User?.Language, () => ReadAccountHabitsAsync(request.UserId, cancellationToken)));
        return response.IsSuccess && evalTrace is not null
            ? Result.Success(response.Value with { EvalTrace = evalTrace.Build(timer.Complete()) })
            : response;
    }

    /// <summary>
    /// Each habit of the account, for the app list order of a same-title group. The turn snapshot serves the read
    /// until a write of the turn invalidates it.
    /// </summary>
    private async Task<AccountHabits> ReadAccountHabitsAsync(Guid userId, CancellationToken ct) =>
        AccountHabits.Of(ChatTurnReadScope.For(userId)?.Habits
            ?? await data.HabitRepository.FindAsync(habit => habit.UserId == userId, ct));

    private async Task<IReadOnlyList<string>> ResolveTurnFeatureFlagsAsync(Guid userId, CancellationToken ct)
    {
        var scope = ChatTurnReadScope.For(userId);
        if (scope?.EnabledFlags is { } cached) return cached;
        var flags = await data.FeatureFlagService.GetEnabledKeysForUserAsync(userId, ct);
        if (scope is not null) scope.EnabledFlags = flags;
        return flags;
    }

    /// <summary>
    /// The model reads a message with a sign of danger. When no answer comes, for any reason, the person still gets the help line,
    /// and it costs no message.
    /// </summary>
    private async Task<Result<ChatResponse>> AnswerAsync(ProcessUserChatCommand request, ChatTurnState recording,
        ChatEvalTraceCollector? evalTrace, CancellationToken cancellationToken)
    {
        Result<ChatResponse> result;
        try
        {
            result = await HandleCoreAsync(request, recording, evalTrace, cancellationToken);
        }
        catch (Exception exception) when (recording.DangerSign && exception is not ConversationErasedException)
        {
            logger.LogError(exception, "A turn with a sign of danger failed for {UserId}, and the person gets the help line", request.UserId);
            result = Result.Failure<ChatResponse>(ErrorMessages.AiUnavailable);
        }
        if (!recording.DangerSign) return result;
        var user = ChatTurnReadScope.For(request.UserId)?.User;
        var locales = recording.DangerWords != CrisisLocales.None ? recording.DangerWords
            : LocaleHelper.IsPortuguese(ChatLocale.Resolve(request.ClientContext, user?.Language)) ? CrisisLocales.Portuguese : CrisisLocales.English;
        if (result.IsFailure)
        {
            recording.MessageAllowanceConsumed = false;
            return await HandleCrisisTurnAsync(request, locales);
        }
        if (CrisisSupportGuard.NamesHelp(result.Value.AiMessage)) CaptureHelpShown(locales, "model");
        return result;
    }

    /// <summary>Tools that read at the same time report their steps to one response, and a response takes one write at a time.</summary>
    private static Func<ChatStreamEvent, Task> OneAtATime(Func<ChatStreamEvent, Task> sink)
    {
        var place = new SemaphoreSlim(1, 1);
        return async item =>
        {
            await place.WaitAsync();
            try { await sink(item); }
            finally { place.Release(); }
        };
    }

    private async Task<Result<ChatResponse>> HandleCoreAsync(ProcessUserChatCommand request,
        ChatTurnState recording, ChatEvalTraceCollector? evalTrace, CancellationToken cancellationToken)
    {
        if (request.BlockAnswer is not null)
        {
            var preparedConversation = await PrepareConversationAsync(request, recording, cancellationToken);
            if (preparedConversation.IsFailure) return preparedConversation.PropagateError<ChatResponse>();
            request = preparedConversation.Value;
            recording.Enabled = true;
            var moderationFlags = await data.FeatureFlagService.GetEnabledKeysForUserAsync(request.UserId, cancellationToken);
            ChatContext? choiceContext = null;
            var answerService = new AiBlockAnswerService(execution.BlockStore, execution.UnitOfWork,
                execution.PayGateService, execution.OperationExecutor, data.UserRepository, execution.ProductAnalytics,
                data.FeatureFlagService, execution.PendingOperationStore, execution.UserDateService, logger, execution.PendingOperationPreviewer, execution.BlockAnswerTimeout,
                prepared =>
                {
                    recording.UserContent = prepared.DisplayMessage ?? prepared.Message;
                    recording.Enabled = !prepared.IsReplay;
                    recording.MessageAllowanceConsumed = prepared.MessageAllowanceConsumed;
                }, recording.ToolCalls.Add);
            return await answerService.ExecuteAsync(request, prepared =>
            {
                if (prepared.Refused)
                {
                    recording.Enabled = false;
                    return RefuseModeratedTurnAsync(request, cancellationToken);
                }
                return prepared.Crisis != CrisisLocales.None
                    ? HandleCrisisTurnAsync(request with { Message = prepared.Message }, prepared.Crisis, captureMessage: true)
                    : HandleTurnAsync(request with { Message = prepared.Message }, recording, evalTrace, cancellationToken,
                        prepared.AnsweredAtUtc, choiceContext);
            }, (safetyText, token) => CheckInputAsync(request, recording, token, safetyText, moderationFlags), async (safetyText, token) =>
            {
                var loaded = await LoadModeratedContextAsync(request, recording, token, safetyText, moderationFlags);
                choiceContext = loaded.Context;
                return loaded.Check;
            }, cancellationToken);
        }
        var (inputCheck, context) = await LoadModeratedContextAsync(request, recording, cancellationToken);
        if (inputCheck.IsFailure) return inputCheck.PropagateError<ChatResponse>();
        if (inputCheck.Value.Crisis != CrisisLocales.None)
        {
            var enabledFlags = await ResolveTurnFeatureFlagsAsync(request.UserId, cancellationToken);
            var preparedConversation = await PrepareConversationAsync(request, recording, cancellationToken, enabledFlags);
            if (preparedConversation.IsFailure) return preparedConversation.PropagateError<ChatResponse>();
            recording.Enabled = enabledFlags.Contains(FeatureFlagKeys.AiConversationRecording);
            return await HandleCrisisTurnAsync(preparedConversation.Value, inputCheck.Value.Crisis, captureMessage: true);
        }
        if (inputCheck.Value.Refused) return await RefuseModeratedTurnAsync(request, cancellationToken);
        await execution.UnitOfWork.ExecuteInTransactionAsync(async token =>
        {
            await AiBlockLock.AcquireAsync(execution.UnitOfWork, request.UserId, token);
            await execution.BlockStore.InvalidateOpenAsync(request.UserId, token);
        }, cancellationToken);
        return await HandleTurnAsync(request, recording, evalTrace, cancellationToken, loadedContext: context);
    }

    private async Task<(Result<ChatInputCheck> Check, ChatContext? Context)> LoadModeratedContextAsync(
        ProcessUserChatCommand request, ChatTurnState recording, CancellationToken cancellationToken, string? safetyText = null, IReadOnlyList<string>? enabledFlags = null)
    {
        using var contextCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var moderationTask = CheckInputAsync(request, recording, cancellationToken, safetyText, enabledFlags);
        if (moderationTask.IsCompleted)
        {
            var completedCheck = await moderationTask;
            if (completedCheck.IsFailure || completedCheck.Value.Stops)
                return (completedCheck, null);
        }
        var contextTask = execution.UnitOfWork.HasActiveTransaction
            ? execution.UnitOfWork.ExecuteInSavepointAsync(
                token => LoadChatContextAsync(request, token), contextCancellation.Token)
            : LoadChatContextAsync(request, contextCancellation.Token);
        Result<ChatInputCheck> inputCheck;
        try
        {
            inputCheck = await moderationTask;
        }
        catch
        {
            await CancelContextAsync();
            throw;
        }
        if (inputCheck.IsFailure || inputCheck.Value.Stops)
        {
            await CancelContextAsync();
            return (inputCheck, null);
        }
        var contextResult = await contextTask;
        if (contextResult.IsFailure)
            return (contextResult.PropagateError<ChatInputCheck>(), null);
        return (inputCheck, contextResult.Value);

        async Task CancelContextAsync()
        {
            await contextCancellation.CancelAsync();
            try
            {
                await contextTask;
            }
            catch (OperationCanceledException) when (contextCancellation.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    /// <summary>
    /// Checks the new message and the earlier ones, each on its own, so an earlier message of danger does not mark the new one.
    /// It is the one check for a message and for the answer to a block. The service cannot tell an everyday phrase ("sem me matar")
    /// from danger. So a sign of self-harm does not end the turn: the model gets the sign, reads the message and decides. When the
    /// service gives no answer, plain words of danger still get the help line.
    /// </summary>
    private async Task<Result<ChatInputCheck>> CheckInputAsync(ProcessUserChatCommand request, ChatTurnState recording,
        CancellationToken cancellationToken, string? answerText = null, IReadOnlyList<string>? enabledFlags = null)
    {
        using var phase = ChatTurnTimer.Measure(ChatPhase.Moderation);
        var message = answerText ?? request.Message;
        var checks = await Task.WhenAll(CheckAsync(ModerationText.Of([message])),
            CheckAsync(ModerationText.Of((request.History ?? []).Select(entry => entry.Content))));
        var words = CrisisSupportGuard.Detect(message);
        if (checks.Any(check => check.Unavailable))
            return words != CrisisLocales.None
                && CrisisSupportGuard.IsEnabled(words, enabledFlags ?? await ResolveTurnFeatureFlagsAsync(request.UserId, cancellationToken))
                    ? Result.Success(new ChatInputCheck(false, words)) : Result.Failure<ChatInputCheck>(ErrorMessages.AiUnavailable);
        recording.DangerWords = words;
        recording.DangerSign = checks[0].Flagged && checks[0].Categories.Any(IsSelfHarm);
        return Result.Success(new ChatInputCheck(checks.Any(IsRefused)));

        Task<ModerationResult> CheckAsync(string text) => text.Length == 0 ? Task.FromResult(new ModerationResult(false, false, []))
            : enabledFlags is null ? moderation.CheckTextAsync(text, cancellationToken) : moderation.CheckTextAsync(text, enabledFlags, cancellationToken);
    }

    private static bool IsSelfHarm(string category) => category.StartsWith("self-harm", StringComparison.Ordinal);

    /// <summary>The service adds "violence" to a message of self-harm. Each other category refuses the message.</summary>
    private static bool IsRefused(ModerationResult check) => check.Flagged && !(check.Categories.Any(IsSelfHarm)
        && check.Categories.All(category => IsSelfHarm(category) || category.StartsWith("violence", StringComparison.Ordinal)));

    private async Task<Result<ChatResponse>> RefuseModeratedTurnAsync(ProcessUserChatCommand request, CancellationToken cancellationToken)
    {
        var user = await data.UserRepository.GetByIdAsync(request.UserId, cancellationToken);
        var message = ErrorCopy.Resolve(ErrorCodes.ContentModerationRefused,
            LocaleHelper.IsPortuguese(ChatLocale.Resolve(request.ClientContext, user?.Language)));
        if (request.ClientContext?.SupportsMessageAllowance != true)
            return Result.Failure<ChatResponse>(message, ErrorCodes.ContentModerationRefused);
        if (request.StreamSink is not null)
        {
            await request.StreamSink(ChatStreamEvent.Reset());
            await request.StreamSink(ChatStreamEvent.Delta(message));
        }
        return Result.Success(new ChatResponse(message, [], CorrelationId: request.CorrelationId,
            Parts: request.ClientContext?.SupportsParts == true ? [new ChatTextPart(message)] : null));
    }

    private AiCallDeadline.Budget? StartBlockAnswerDeadline(CancellationToken token, DateTime? answeredAtUtc)
    {
        if (answeredAtUtc is not { } claim || execution.BlockAnswerTimeout is not { } timeout)
            return null;
        var remaining = claim + timeout - TimeProvider.System.GetUtcNow().UtcDateTime;
        return AiCallDeadline.Start(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, TimeProvider.System, token);
    }

    private async Task<Result<ChatResponse>> HandleTurnAsync(ProcessUserChatCommand request, ChatTurnState recording,
        ChatEvalTraceCollector? evalTrace, CancellationToken cancellationToken,
        DateTime? answeredAtUtc = null, ChatContext? loadedContext = null)
    {
        using var answerDeadline = StartBlockAnswerDeadline(cancellationToken, answeredAtUtc);
        cancellationToken = answerDeadline?.Token ?? cancellationToken;
        LogProcessingChatMessage(logger);

        var contextResult = loadedContext is null
            ? await LoadChatContextAsync(request, cancellationToken)
            : Result.Success(loadedContext);
        if (contextResult.IsFailure)
            return contextResult.PropagateError<ChatResponse>();

        var context = contextResult.Value;
        recording.Enabled = context.EnabledFeatureFlags.Contains(FeatureFlagKeys.AiConversationRecording);
        var preparedConversation = await PrepareConversationAsync(request, recording, cancellationToken, context.EnabledFeatureFlags);
        if (preparedConversation.IsFailure) return preparedConversation.PropagateError<ChatResponse>();
        request = preparedConversation.Value;
        var plan = GetAnalyticsPlan(context.User);
        var telemetry = new AiTurnTelemetry(request.CorrelationId, plan);
        try
        {
            request = ApplyClientKillFlags(request, context.EnabledFeatureFlags);
            CaptureFollowUpSentEvent(request, context.User);
            var result = await RunChargedAsync(request, recording,
                () => RunLoopAsync(request, context, recording, evalTrace, telemetry, answeredAtUtc, cancellationToken), cancellationToken);
            if (result.IsSuccess)
            {
                var readable = ChatResponseNegotiation.ForPendingPreview(result.Value,
                    request.ClientContext?.SupportsParts == true,
                    context.Language);
                if (!ReferenceEquals(readable, result.Value))
                {
                    if (request.StreamSink is { } sink)
                    {
                        await sink(ChatStreamEvent.Reset());
                        await sink(ChatStreamEvent.Delta(readable.AiMessage!));
                    }
                    result = Result.Success(readable);
                }
            }
            if (result.IsSuccess && !HasDisplayableAnswer(result.Value))
            {
                var outputKinds = (result.Value.Parts ?? []).GroupBy(part => part switch
                {
                    ChatBlockPart block => block.Kind,
                    ChatTextPart => "text",
                    _ => "unknown"
                }).ToDictionary(group => group.Key, group => group.Count());
                logger.LogWarning("Empty composed AI answer at round {RoundIndex}; output kinds {OutputKinds} for {UserId} {CorrelationId}",
                    telemetry.RoundCount, JsonSerializer.Serialize(outputKinds), request.UserId, request.CorrelationId);
                return Result.Success(await ChatResponseNegotiation.RecoverEmptyAnswerAsync(request, context.Language, result.Value, cancellationToken));
            }
            return result;
        }
        finally
        {
            CaptureMessageAnalytics(request.UserId, plan, telemetry);
        }
    }

    /// <summary>
    /// Takes one message of the allowance for the turn, and gives it back when the turn ends with no answer. The block answer
    /// service takes the message of a block answer, because its claim owns the refund.
    /// </summary>
    private async Task<Result<ChatResponse>> RunChargedAsync(ProcessUserChatCommand request, ChatTurnState recording,
        Func<Task<Result<ChatResponse>>> run, CancellationToken cancellationToken)
    {
        if (request.BlockAnswer is not null) return await run();
        var charge = await execution.PayGateService.TryConsumeAiMessage(request.UserId, execution.UnitOfWork, cancellationToken);
        if (charge.IsFailure) return charge.PropagateError<ChatResponse>();
        recording.MessageAllowanceConsumed = true;
        var answered = false;
        DateOnly? chargedDate = null;
        try
        {
            chargedDate = (await data.UserRepository.GetByIdAsync(request.UserId, cancellationToken))?.AiMessagesLocalDate;
            var result = await run();
            answered = result.IsSuccess;
            return result;
        }
        finally
        {
            if (!answered) await RefundAsync(request.UserId, chargedDate, recording);
        }
    }

    private async Task RefundAsync(Guid userId, DateOnly? chargedDate, ChatTurnState recording)
    {
        try
        {
            execution.UnitOfWork.ResetTracking();
            var date = chargedDate ?? await execution.UserDateService.GetUserTodayAsync(userId, CancellationToken.None);
            var refund = await execution.PayGateService.RefundAiMessage(userId, date, execution.UnitOfWork, CancellationToken.None);
            if (refund.IsSuccess) recording.MessageAllowanceConsumed = false;
            else logger.LogWarning("The message of a failed AI turn was not refunded for {UserId}: {ErrorCode}", userId, refund.ErrorCode);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The message of a failed AI turn was not refunded for {UserId}", userId);
        }
    }

    private static bool HasDisplayableAnswer(ChatResponse response) =>
        !string.IsNullOrWhiteSpace(response.AiMessage)
        || response.Parts?.Any(part => part is ChatBlockPart || part is ChatTextPart text && !string.IsNullOrWhiteSpace(text.Text)) == true
        || response.Actions.Count > 0 || response.PendingOperations is { Count: > 0 }
        || response.Operations?.Any(operation => operation.Status is AgentOperationStatus.Failed
            or AgentOperationStatus.Denied or AgentOperationStatus.UnsupportedByPolicy) == true
        || response.HabitList is not null || response.GoalList is not null || response.MetricsCard is not null
        || response.PeriodInsight is not null || response.DaySummary is not null || response.Streak is not null
        || response.Calendar is not null || response.RecordLists is { Count: > 0 } || response.AccountRows is not null;

    private void CaptureMessageAnalytics(Guid userId, string? plan, AiTurnTelemetry telemetry)
    {
        var properties = new Dictionary<string, object>
        {
            ["round_count"] = telemetry.RoundCount,
            ["tool_call_count"] = telemetry.ToolCallCount
        };
        if (plan is not null)
            properties["plan"] = plan;
        AnalyticsCapture.SafeCaptureUserEvent(execution.ProductAnalytics, logger, userId, plan,
            "ai_message_sent", properties);
    }

    private static string GetAnalyticsPlan(User? user) =>
        user?.Plan.ToString() ?? nameof(UserPlan.Free);

    private static ProcessUserChatCommand ApplyClientKillFlags(
        ProcessUserChatCommand request,
        IReadOnlyList<string> enabledFlags)
    {
        if (request.ClientContext is not { } clientContext)
            return request;

        return request with
        {
            ClientContext = clientContext with
            {
                SupportsPendingOperationChanges = clientContext.SupportsPendingOperationChanges == true
                    && !enabledFlags.Contains(FeatureFlagKeys.AiChangePreviewDisabled, StringComparer.OrdinalIgnoreCase),
                SupportsToolSteps = clientContext.SupportsToolSteps == true
                    && !enabledFlags.Contains(FeatureFlagKeys.AiToolStepsDisabled, StringComparer.OrdinalIgnoreCase),
                SupportsParts = clientContext.SupportsParts == true
                    && !enabledFlags.Contains(FeatureFlagKeys.AiPartsDisabled, StringComparer.OrdinalIgnoreCase),
                SupportsFollowUps = clientContext.SupportsFollowUps == true
                    && !enabledFlags.Contains(FeatureFlagKeys.AiFollowUpsDisabled, StringComparer.OrdinalIgnoreCase)
            }
        };
    }

    private void CaptureFollowUpSentEvent(ProcessUserChatCommand request, User? user)
    {
        if (user is null || request.ClientContext?.MessageOrigin != "followUp")
            return;

        AnalyticsCapture.SafeCaptureUserEvent(
            execution.ProductAnalytics, logger, request.UserId, user.Plan.ToString(),
            "ai_follow_up_sent",
            new Dictionary<string, object>
            {
                ["platform"] = request.ClientContext.Platform ?? "unknown"
            });
    }

    private void CaptureFollowUpsEmittedEvent(
        ProcessUserChatCommand request,
        User? user,
        IReadOnlyList<string>? followUps)
    {
        if (user is null || followUps is null)
            return;

        AnalyticsCapture.SafeCaptureUserEvent(
            execution.ProductAnalytics, logger, request.UserId, user.Plan.ToString(),
            "chat_follow_ups_emitted",
            new Dictionary<string, object>
            {
                ["count"] = followUps.Count,
                ["platform"] = request.ClientContext?.Platform ?? "unknown"
            });
    }

    private void CaptureChangePreviewEvents(
        ProcessUserChatCommand request,
        User? user,
        IReadOnlyList<PendingAgentOperation> pendingOperations)
    {
        if (user is null)
            return;

        var previews = pendingOperations.Where(item => item.Changes is not null).ToArray();
        if (previews.Length > 0)
        {
            AnalyticsCapture.SafeCaptureUserEvent(
                execution.ProductAnalytics,
                logger,
                request.UserId,
                user.Plan.ToString(),
                "chat_change_preview_card_emitted",
                new Dictionary<string, object>
                {
                    ["platform"] = request.ClientContext?.Platform ?? "unknown",
                    ["kind"] = previews[0].CapabilityId,
                    ["kinds"] = previews.Select(preview => preview.CapabilityId).Distinct().ToArray(),
                    ["preview_count"] = previews.Length
                });
        }
    }

    private async Task<Result<ChatResponse>> HandleCrisisTurnAsync(
        ProcessUserChatCommand request,
        CrisisLocales locales,
        bool captureMessage = false)
    {
        if (captureMessage)
            CaptureMessageAnalytics(request.UserId, null, new AiTurnTelemetry(request.CorrelationId));
        var message = await CompleteCrisisReplyAsync(
            request, CrisisSupportGuard.FallbackMessage(locales), locales,
            request.StreamSink is null ? "batch" : "stream");
        return Result.Success(new ChatResponse(message, [], CorrelationId: request.CorrelationId));
    }

    private async Task<string> CompleteCrisisReplyAsync(
        ProcessUserChatCommand request,
        string? reply,
        CrisisLocales locales,
        string deliveryPath)
    {
        var finalText = CrisisSupportGuard.EnsureResources(reply, locales, request.History);
        if (request.StreamSink is not null)
        {
            await request.StreamSink(ChatStreamEvent.Reset());
            await request.StreamSink(ChatStreamEvent.Delta(finalText));
        }

        if (finalText.Contains(CrisisSupportGuard.EnglishResource, StringComparison.Ordinal)
            || finalText.Contains(CrisisSupportGuard.PortugueseResource, StringComparison.Ordinal))
        {
            CaptureHelpShown(locales, deliveryPath);
        }

        return finalText;
    }

    private void CaptureHelpShown(CrisisLocales locales, string deliveryPath) =>
        AnalyticsCapture.SafeCaptureAggregateEvent(execution.ProductAnalytics, logger, "ai_crisis_resources_shown", new Dictionary<string, object>
        {
            ["count"] = 1,
            ["locale"] = CrisisSupportGuard.LocaleLabel(locales),
            ["delivery_path"] = deliveryPath
        });

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Processing AI turn")]
    private static partial void LogProcessingChatMessage(ILogger logger);

    [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "Fetching context from database...")]
    private static partial void LogFetchingContext(ILogger logger);
}
