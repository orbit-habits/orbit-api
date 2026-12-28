using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Loop;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

/// <summary>
/// The answer to one message: the model gets the account, the tools and the conversation, calls the tools that it needs,
/// reads each result, and writes the answer. The server adds no rule about the request. It keeps what is not the choice
/// of a model: who owns the data, the approval of each change, the limits of the plan and the cost of a message.
/// </summary>
public partial class ProcessUserChatCommandHandler
{
    private const int HistoryStep = 10, ChangeNames = 20;
    private const int MostRounds = 24;
    private const int ReadsAtOnce = 6;
    private const string DangerNote = """
        The safety filter marks the message right after this note as a possible sign that the person wants to hurt themselves. The filter is often wrong about everyday phrases.
        If the person may be in danger, or if you cannot tell, follow the rule for danger and change nothing. If it is only a way to speak, do the request as usual and do not mention this note.
        """;

    private async Task<Result<ChatResponse>> RunLoopAsync(ProcessUserChatCommand request, ChatContext context, ChatTurnState recording,
        ChatEvalTraceCollector? evalTrace, AiTurnTelemetry telemetry, DateTime? answerClaim, CancellationToken ct)
    {
        var turn = new LoopTurn(new ShortIds()) { AnswerClaim = answerClaim };
        var account = turn.Account = await LoadAccountRecordsAsync(request, context, ct);
        var earlier = await LoadConversationPreviewsAsync(request, ct);
        var parts = new AnswerParts(account, turn, execution.BlockStore, logger);
        var stream = request.StreamSink is { } sink ? new AnswerStream(text => sink(ChatStreamEvent.Delta(text)), ReadsLiveBlocks(request) ? block =>
            parts.Read(block) is { } part && ChatResponseNegotiation.BlockForClient(part, request.ClientContext, context.EnabledFeatureFlags) is { } shown
                ? sink(ChatStreamEvent.Block(shown)) : Task.CompletedTask : null, () => sink(ChatStreamEvent.Reset())) : null;
        Func<AiStreamEvent, Task>? deltas = stream is null ? null : item => item.Text is { } text ? stream.WriteAsync(text) : stream.RestartRoundAsync();
        var history = ReadAgain(request.History ?? []);
        var words = AccountText.Write(request.UserId, Talk(request.PendingOperationConversation, history), AccountPicture.Read(account, turn.Ids),
            EarlierChanges(earlier, turn), recording.DangerSign ? [AccountPicture.Now(account), DangerNote] : [AccountPicture.Now(account)], cache);
        try
        {
            var step = await ai.IntentService.SendWithToolsAsync(new AiToolRequest(request.Message, LoopInstructions.Text, LoopTools.Declarations,
                request.UserId, request.ImageData, request.ImageMimeType,
                [.. history.Select(entry => entry with { Content = turn.Ids.Shorten(entry.Content), News = words.Told.GetValueOrDefault(entry.Order) })])
            {
                AccountContext = words.Text,
                DynamicContext = words.News,
                Telemetry = telemetry
            }, deltas, ct);
            recording.UsedModel = true;
            var wasSilent = false;
            for (var round = 1; ; round++)
            {
                if (step.IsFailure) return await EndWithoutAnswerAsync(request, context, turn, recording, step);
                var response = step.Value;
                turn.Tokens += response.RequestBudgetTokenCount ?? response.ReportedTokenCount;
                if (!string.IsNullOrWhiteSpace(response.TextMessage)) turn.Words.Add(response.TextMessage.Trim());
                if (stream is not null) await stream.EndRoundAsync();
                turn.IsCut = response.IsTruncated;
                if (turn.IsCutToNothing)
                    return await EndWithoutAnswerAsync(request, context, turn, recording, Result.Failure<AiResponse>(ErrorMessages.AiEmptyResponse));
                if (turn.IsCut || !response.HasToolCalls && turn.Words.Count > 0) break;
                var isSilent = !response.HasToolCalls;
                if (isSilent && wasSilent) return await EndWithoutAnswerAsync(request, context, turn, recording, Result.Failure<AiResponse>(ErrorMessages.AiEmptyResponse));
                wasSilent = isSilent;
                if (round > MostRounds) return await EndWithoutAnswerAsync(request, context, turn, recording, Result.Failure<AiResponse>(ErrorMessages.AiUnavailable));
                var outputs = response.HasToolCalls ? await RunCallsAsync(response.ToolCalls!, request, turn, recording, evalTrace, ct) : [];
                var last = round == MostRounds || turn.Tokens >= AppConstants.MaxAiRequestTotalTokens;
                step = await ai.IntentService.ContinueAsync(response.ConversationContext!, outputs,
                    last ? "Write the answer to the person now, with what you have. Say what is not done." : response.HasToolCalls ? null : "Write the answer to the person now.",
                    last, deltas, ct);
            }
            MarkUnfinished(request, context, turn, recording);
            return await EndWithAnswerAsync(request, context, parts, turn, ct);
        }
        catch
        {
            execution.UnitOfWork.ResetTracking();
            await WithdrawAllAsync(request.UserId, turn);
            throw;
        }
    }

    /// <summary>An app that reads a live block also names the chart in its kinds.</summary>
    private static bool ReadsLiveBlocks(ProcessUserChatCommand request) =>
        request.ClientContext?.PartKinds?.Contains(ChartCard.BlockKind, StringComparer.Ordinal) == true;

    private async Task<AccountRecords> LoadAccountRecordsAsync(ProcessUserChatCommand request, ChatContext context, CancellationToken ct)
    {
        using var phase = ChatTurnTimer.Measure(ChatPhase.PromptBuild);
        var from = context.UserToday.AddDays(-AccountPicture.Days);
        var habits = await data.HabitRepository.FindAsync(habit => habit.UserId == request.UserId && !habit.IsDeleted, query => query
            .Include(habit => habit.Tags).Include(habit => habit.Logs.Where(log => !log.IsDeleted && log.Date >= from)).AsNoTracking().AsSplitQuery(), ct);
        var goals = await data.GoalRepository.FindAsync(goal => goal.UserId == request.UserId && !goal.IsDeleted && goal.Status == GoalStatus.Active,
            query => query.Include(goal => goal.Habits).AsNoTracking(), ct);
        var zone = TimeZoneHelper.FindTimeZone(context.User?.TimeZone);
        var day = await HabitTodaySnapshot.ReadAsync(habits, context.UserToday, context.User?.WeekStartDay ?? 1, execution.ScheduleLogReader, ct);
        return new(context.User, habits, goals, context.UserTags, day, context.UserToday,
            TimeZoneInfo.ConvertTimeFromUtc((timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime, zone), zone,
            LocaleHelper.IsPortuguese(context.Language) ? "pt-BR" : "en");
    }

    /// <summary>
    /// The messages that the model reads again. The start moves in steps, not with each message, because the provider keeps
    /// only a text with the same start.
    /// </summary>
    internal static IReadOnlyList<ChatHistoryMessage> ReadAgain(IReadOnlyList<ChatHistoryMessage> history)
    {
        var characters = history.Sum(entry => entry.Content.Length);
        var skipped = 0;
        for (; skipped < history.Count; characters -= history[skipped++].Content.Length)
            if (characters <= AppConstants.MaxAiHistoryTranscriptCharacters && (history[skipped].Order == 0 || (history[skipped].Order - 1) % HistoryStep == 0))
                return [.. history.Skip(skipped)];
        return [.. history.Reverse().TakeWhile(entry => (characters += entry.Content.Length) <= AppConstants.MaxAiHistoryTranscriptCharacters).Reverse()];
    }

    /// <summary>The place of this message, when the server keeps the conversation.</summary>
    private static AccountTalk? Talk(PendingOperationConversation? conversation, IReadOnlyList<ChatHistoryMessage> history) =>
        conversation is { UsesServerHistory: true } && history.All(entry => entry.Order > 0)
            ? new(conversation.Id, (history.LastOrDefault()?.Order ?? 0) + 1, history.Select(entry => entry.Order).ToHashSet()) : null;

    /// <summary>One line for each change of the conversation, with its outcome.</summary>
    internal static IReadOnlyList<PreparedChange> EarlierChanges(IReadOnlyList<PendingAgentOperationPreview> earlier, LoopTurn turn) => [.. earlier.Select(change =>
    {
        var outcome = change.Outcome switch
        {
            "approved" => "approved and saved",
            "rejected" => "refused by the person",
            "expired" => "too old, not saved",
            _ => "still waits for the approval"
        };
        var arguments = turn.Output(ProactiveProposal.WithoutMetadata(change.CurrentArguments));
        var names = (change.Proposal.Items ?? []).Select(item => AccountPicture.Line(item.EntityName, 80)).Where(name => name.Length > 0 && !arguments.Contains(name, StringComparison.Ordinal)).Take(ChangeNames).ToArray();
        return new PreparedChange($"[{turn.Ids.Of(change.Proposal.Id)}] {outcome}: {change.Proposal.DisplayName}{(names.Length == 0 ? string.Empty : $" ({string.Join(", ", names)})")} {arguments}",
            change.Outcome is "pending" or "edited");
    })];

    private async Task<IReadOnlyList<AiToolOutput>> RunCallsAsync(IReadOnlyList<AiToolCall> calls, ProcessUserChatCommand request, LoopTurn turn,
        ChatTurnState recording, ChatEvalTraceCollector? evalTrace, CancellationToken ct)
    {
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var restored = calls.Select(call => call with { Args = ShortIds.RepeatsAField(call.Args) ? JsonSerializer.SerializeToElement(call.Args.GetRawText()) : turn.Ids.Restore(call.Args) }).ToArray();
        var reads = restored.Where(call => ai.ToolRegistry.GetTool(call.Name) is { IsReadOnly: true }).ToArray();
        using var places = new SemaphoreSlim(ReadsAtOnce);
        var results = await Task.WhenAll(reads.Select(async call =>
        {
            await places.WaitAsync(ct);
            try
            {
                using var scope = execution.ServiceScopeFactory.CreateScope();
                return await RunCallAsync(call, request, turn, scope.ServiceProvider.GetRequiredService<IAgentOperationExecutor>(), ct);
            }
            finally { places.Release(); }
        }));
        for (var index = 0; index < reads.Length; index++) outputs[reads[index].Id] = await SettleAsync(reads[index], results[index]);
        foreach (var call in restored.Except(reads))
            outputs[call.Id] = call is { Name: LoopTools.Withdraw, Args.ValueKind: JsonValueKind.Object } ? await WithdrawAsync(call, request, turn, ct)
                : !turn.SentCalls.Add(AgentOperationFingerprint.Compute(call.Name, call.Args.GetRawText()))
                    ? turn.Output(new { status = "already_waiting", note = "The same change already waits.", waiting_changes = turn.WaitingList(), open_tasks_outside = turn.TasksOutside(), items_with_no_icon = turn.ItemsWithNoIcon() })
                    : await SettleAsync(call, await RunWriteAsync(call, request, turn, ct));
        return [.. calls.Select(call => new AiToolOutput(call.Id, outputs[call.Id]))];

        async Task<string> SettleAsync(AiToolCall call, CallResult made)
        {
            var response = made.Response;
            var output = response is null ? turn.Output(new { error = made.Error }) : await RegisterAsync(call, response, request, turn, ct);
            var error = made.Error ?? (response?.Operation is { Status: not (AgentOperationStatus.Succeeded or AgentOperationStatus.PendingConfirmation) } failed ? BuildToolError(failed) : null);
            var success = error is null;
            if (!success && ai.ToolRegistry.GetTool(call.Name) is { IsReadOnly: false }) turn.Refusals.Add(response?.Operation.ErrorCode ?? call.Name);
            if (!success) turn.SentCalls.Remove(AgentOperationFingerprint.Compute(call.Name, call.Args.GetRawText()));
            var result = new AiToolCallResult(call.Name, call.Id, success, response?.Operation.TargetId, null, error, response?.PendingOperation?.Items?.Select(item => item.EntityName).ToArray());
            recording.ToolCalls.Add(new ConversationToolCall(call.Id, call.Name, call.Args, success, error));
            recording.ToolResults.Add(result);
            evalTrace?.Record(call, result with { Payload = LoopTurn.Read(output) }, response?.Operation.Status);
            return output;
        }
    }

    /// <summary>The answer of the server to one call, or the reason why the call did not start.</summary>
    private sealed record CallResult(AgentExecuteOperationResponse? Response, string? Error = null);

    private async Task<CallResult> RunCallAsync(AiToolCall call, ProcessUserChatCommand request, LoopTurn turn,
        IAgentOperationExecutor executor, CancellationToken ct)
    {
        using var phase = ChatTurnTimer.Measure(ChatPhase.ToolCall);
        if (call.Args.ValueKind != JsonValueKind.Object) return new(null, "The arguments must be one JSON object with each field one time. They are no such object, or a field is there two times. Send the call again.");
        if (!LoopTools.Names.Contains(call.Name) || ai.ToolRegistry.GetTool(call.Name) is not { } tool
            || ai.CatalogService.GetCapabilityByChatTool(call.Name) is not { } capability) return new(null, $"There is no tool with the name {call.Name}.");
        if (tool is IArgumentCheckTool check && await check.CheckArgumentsAsync(call.Args, request.UserId, ct) is { IsFailure: true } refusal)
            return new(null, refusal.Error);
        var access = tool.IsReadOnly ? "read" : "write";
        Func<Task>? started = request.StreamSink is { } sink && request.ClientContext?.SupportsToolSteps == true ? async () =>
        {
            bool isNew;
            lock (turn.Steps) isNew = turn.Steps.Add(capability.Domain + access);
            if (isNew) await sink(ChatStreamEvent.Step(capability.Domain, access));
        }
        : null;
        var response = await DispatchToolCallAsync(call, request, executor, started, ct);
        if (response.Operation.Status == AgentOperationStatus.Succeeded && !tool.IsReadOnly) ChatTurnReadScope.For(request.UserId)?.InvalidateHabits();
        return new(response with { Operation = response.Operation with { Access = access } });
    }

    /// <summary>
    /// A write of a block answer commits together with the reply that a retry of the answer gets. When the turn stops later,
    /// the block keeps its answer, and the write does not run a second time.
    /// </summary>
    private async Task<CallResult> RunWriteAsync(AiToolCall call, ProcessUserChatCommand request, LoopTurn turn, CancellationToken ct)
    {
        if (turn.AnswerClaim is not { } claim) return await RunCallAsync(call, request, turn, execution.OperationExecutor, ct);
        CallResult? made = null;
        try
        {
            await execution.UnitOfWork.ExecuteOnceInTransactionAsync(async token =>
            {
                await AiBlockLock.AcquireAsync(execution.UnitOfWork, request.UserId, token);
                var block = await execution.BlockStore.GetAsync(request.BlockAnswer!.BlockId, request.UserId, token);
                if (block?.AnsweredAtUtc != claim || block.ResponseJson is not null)
                    throw new InvalidOperationException("Block answer reservation was lost.");
                made = await RunCallAsync(call, request, turn, execution.OperationExecutor, token);
                if (made.Response?.Operation is not { Status: AgentOperationStatus.Succeeded or AgentOperationStatus.PendingConfirmation } operation)
                    throw new RefusedWriteException();
                if (operation.Status != AgentOperationStatus.Succeeded || BuildActionResult(call, ToToolResult(operation)) is not { } action) return;
                await execution.UnitOfWork.SaveChangesAsync(token);
                var user = await data.UserRepository.GetByIdAsync(request.UserId, token);
                var words = ErrorCopy.Resolve("chat.answer.savedWithoutReply", LocaleHelper.IsPortuguese(ChatLocale.Resolve(request.ClientContext, user?.Language)));
                var reply = new ChatResponse(words, [.. turn.Actions, action], CorrelationId: request.CorrelationId,
                    Parts: request.ClientContext?.SupportsParts == true ? [new ChatTextPart(words)] : null);
                if (!await execution.BlockStore.CheckpointAnswerAsync(block.Id, request.UserId, claim, JsonSerializer.Serialize(reply, ChatStreamEvent.SerializerOptions), token))
                    throw new InvalidOperationException("Block answer reservation was lost.");
            }, ct);
        }
        catch (RefusedWriteException)
        {
            return made!;
        }
        return made!;
    }

    /// <summary>Rolls back the transaction of a write that did not succeed.</summary>
    private sealed class RefusedWriteException : Exception;

    /// <summary>Keeps the result for the answer and says to the model what happened.</summary>
    private async Task<string> RegisterAsync(AiToolCall call, AgentExecuteOperationResponse response, ProcessUserChatCommand request, LoopTurn turn, CancellationToken ct)
    {
        var operation = response.Operation;
        if (response.PolicyDenial is { } denial) turn.Denials.Add(denial);
        if (operation.Status == AgentOperationStatus.PendingConfirmation && response.PendingOperation is { } pending)
        {
            if (!turn.Waiting.Exists(change => change.Preview.Id == pending.Id) && await execution.PendingOperationStore.GetExecutionAsync(request.UserId, pending.Id, ct) is { } stored)
                turn.Waiting.Add(new(pending, call.Name, AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText())));
            return turn.Output(new { status = "waits_for_approval", change_id = pending.Id, notes = pending.Items?.SelectMany(item => item.ValidationErrors ?? []).ToArray() is { Length: > 0 } errors ? errors : null, waiting_changes = turn.WaitingList(), open_tasks_outside = turn.TasksOutside(), items_with_no_icon = turn.ItemsWithNoIcon() });
        }
        if (operation.Status != AgentOperationStatus.Succeeded)
            return turn.Output(new { error = BuildToolError(operation), code = operation.ErrorCode, details = operation.Payload });
        if (operation.Payload is NeedsClarificationPayload missing)
            return turn.Output(new { error = "A value is missing.", missing = missing.MissingArgumentKey, question = missing.Question, options = missing.QuickActions });
        turn.Operations.Add(operation with { Payload = null, ReadBlock = null });
        if (operation.Payload is FeatureHelpResult help) turn.Surfaces.AddRange(help.RelatedSurfaces.Except(turn.Surfaces));
        if (operation.Payload is BulkNoChangesOutcome) return turn.Output(new { status = "nothing_to_change", note = "The matching habits already have this value." });
        var tool = ai.ToolRegistry.GetTool(call.Name)!;
        if (!tool.IsReadOnly && BuildActionResult(call, ToToolResult(operation)) is { } action) turn.Actions.Add(action);
        var card = operation.ReadBlock is { } block ? turn.AddCard(block) : null;
        object? details = operation.Payload switch
        {
            HabitListCard => operation.TargetName,
            HabitMonthCard month => HabitMonthModelPayload.From(month),
            { } payload => payload,
            null => operation.TargetName
        };
        return turn.Output(tool.IsReadOnly ? new { result = details, card } : new { status = "saved", result = details });
    }

    /// <summary>Takes back waiting changes. A change of an earlier message closes when this answer reaches the person.</summary>
    private async Task<string> WithdrawAsync(AiToolCall call, ProcessUserChatCommand request, LoopTurn turn, CancellationToken ct)
    {
        var asked = (JsonArgumentParser.ParseStringArray(call.Args, "change_ids") ?? []).Select(turn.Ids.Find).ToArray();
        var open = (await execution.PendingOperationStore.GetOpenIdsAsync(request.UserId, ct)).ToHashSet();
        var unknown = asked.Count(id => id is not { } change || !open.Contains(change));
        foreach (var id in asked.OfType<Guid>().Where(open.Contains))
        {
            if (turn.Waiting.Find(change => change.Preview.Id == id) is not { } own) { turn.WithdrawnEarlier.Add(id); continue; }
            await WithdrawAsync(request.UserId, own);
            turn.Waiting.Remove(own);
            turn.SentCalls.Clear();
        }
        return turn.Output(new { status = "withdrawn", not_found = unknown == 0 ? (int?)null : unknown, waiting_changes = turn.WaitingList(), open_tasks_outside = turn.TasksOutside(), items_with_no_icon = turn.ItemsWithNoIcon() });
    }

    private Task<bool> WithdrawAsync(Guid userId, WaitingChange change) =>
        execution.PendingOperationStore.WithdrawAsync(userId, change.Preview.Id, change.Fingerprint);

    private async Task WithdrawAllAsync(Guid userId, LoopTurn turn)
    {
        foreach (var change in turn.Waiting) await WithdrawAsync(userId, change);
        turn.Waiting.Clear();
    }

    /// <summary>
    /// A change that the server refused and that the model did not get right in the same message. The evaluation reads these
    /// messages, so a request that fails for a real person becomes one of its conversations.
    /// </summary>
    private static void MarkUnfinished(ProcessUserChatCommand request, ChatContext context, LoopTurn turn, ChatTurnState recording)
    {
        if (recording.DangerSign || turn.Waiting.Count > 0 || turn.Actions.Count > 0 || turn.WithdrawnEarlier.Count > 0
            || turn.Refusals.Count == 0 || turn.Denials.Count > 0 || turn.Refusals.Contains(ErrorCodes.HabitLimitReached)) return;
        recording.MarkFailed(request, context.Language, turn.Refusals);
    }

    private async Task<Result<ChatResponse>> EndWithoutAnswerAsync(ProcessUserChatCommand request, ChatContext context, LoopTurn turn,
        ChatTurnState recording, Result<AiResponse> failure)
    {
        if (!recording.DangerSign) recording.MarkFailed(request, context.Language, [failure.ErrorCode]);
        await WithdrawAllAsync(request.UserId, turn);
        if (turn.Actions.Count > 0) await PersistExecutionResultsAsync(request.UserId, turn.Actions, CancellationToken.None);
        return failure.PropagateError<ChatResponse>();
    }

    private async Task<Result<ChatResponse>> EndWithAnswerAsync(ProcessUserChatCommand request, ChatContext context, AnswerParts parts,
        LoopTurn turn, CancellationToken ct)
    {
        var alone = turn.TasksAlone();
        var pending = await JoinWaitingAsync(request, turn, ct);
        if (alone is not null && pending.Count > 0) pending = [.. pending.SkipLast(1), pending[^1] with { StaysAlone = alone }];
        await PersistExecutionResultsAsync(request.UserId, turn.Actions, ct);
        foreach (var id in turn.WithdrawnEarlier)
            if (await execution.PendingOperationStore.GetExecutionAsync(request.UserId, id, ct) is { } stored)
                await execution.PendingOperationStore.CancelAsync(request.UserId, id, AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText()));
        var answer = await parts.BuildAsync(request.UserId, string.Join("\n\n", turn.Words), ct);
        if (turn.IsCut) answer = new([.. answer.Parts, new ChatTextPart(ErrorCopy.Resolve("chat.answer.truncated", LocaleHelper.IsPortuguese(context.Language)))], null);
        await execution.UnitOfWork.SaveChangesAsync(ct);
        CaptureChangePreviewEvents(request, context.User, pending);
        CaptureFollowUpsEmittedEvent(request, context.User, answer.Next);
        var response = new ChatResponse(
            string.Join("\n\n", answer.Parts.Select(part => part is ChatTextPart words ? words.Text : ChatResponseNegotiation.Readable((ChatBlockPart)part, context.Language, context.User?.TimeZone, context.UserToday))),
            turn.Actions, turn.Operations, pending, turn.Denials, request.CorrelationId,
            RelatedSurfaces: turn.Surfaces.Count > 0 ? turn.Surfaces : null, FollowUps: answer.Next, Parts: answer.Parts);
        return Result.Success(ChatResponseNegotiation.ForClient(response, request.ClientContext, context.EnabledFeatureFlags, context.Language, context.User?.TimeZone, context.UserToday));
    }

    /// <summary>
    /// Joins the changes of this message into one card with one approval, when the store can save them together. More changes
    /// than one approval can save give more cards. A joined card takes the place of its members in the turn, so a turn that
    /// fails after this takes the card back.
    /// </summary>
    private async Task<IReadOnlyList<PendingAgentOperation>> JoinWaitingAsync(ProcessUserChatCommand request, LoopTurn turn, CancellationToken ct)
    {
        var open = await execution.PendingOperationStore.GetExecutionsAsync(request.UserId, [.. turn.Waiting.Select(change => change.Preview.Id)], ct);
        turn.Waiting.RemoveAll(change => !open.ContainsKey(change.Preview.Id));
        var changes = turn.Waiting.Select(change => change.Preview).ToArray();
        if (changes.Length < 2) return changes;
        var previewer = execution.PendingOperationPreviewer ?? new PendingOperationChangePreviewer(
            data.HabitRepository, data.GoalRepository, data.TagRepository, execution.UserDateService, ai.ToolRegistry);
        var service = new AccountChangeSetService(execution.PendingOperationStore, previewer, ai.CatalogService, ai.ToolRegistry);
        var cards = new List<PendingAgentOperation>();
        foreach (var part in service.Parts(changes, open))
        {
            var joined = await service.CombineAsync(request.UserId, part, ct, request.ClientContext, conversation: request.PendingOperationConversation);
            if (joined is null) cards.AddRange(part);
            else
            {
                turn.Waiting.RemoveAll(change => joined.MemberIds.Contains(change.Preview.Id));
                if (await execution.PendingOperationStore.GetExecutionAsync(request.UserId, joined.PendingOperation.Id, ct) is { } stored)
                    turn.Waiting.Add(new(joined.PendingOperation, stored.OperationId, AgentOperationFingerprint.Compute(stored.OperationId, stored.Arguments.GetRawText())));
                cards.AddRange([joined.PendingOperation, .. part.Where(change => !joined.MemberIds.Contains(change.Id))]);
            }
        }
        return cards;
    }
}
