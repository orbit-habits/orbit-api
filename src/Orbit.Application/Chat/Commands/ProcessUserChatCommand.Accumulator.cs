using System.Text.Json;
using Orbit.Application.Chat.Models;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;
using Orbit.Domain.ValueObjects;

namespace Orbit.Application.Chat.Commands;

public partial class ProcessUserChatCommandHandler
{
    internal sealed class ToolExecutionAccumulator
    {
        private readonly List<string> _relatedSurfaces = [];
        private readonly HashSet<string> _seenRelatedSurfaces = new(StringComparer.Ordinal);
        private readonly HashSet<string> _calledToolNames = new(StringComparer.Ordinal);
        private readonly HashSet<(string Domain, string Access)> _seenToolSteps = [];
        private readonly HashSet<Guid> _supersededPendingIds = [];
        private readonly HashSet<(Guid Id, AgentOperationStatus Status)> _reportedPendingOutcomes = [];
        private readonly SemaphoreSlim _toolStepGate = new(1, 1);

        /// <summary>A turn that started with no open preview.</summary>
        public ToolExecutionAccumulator() : this(new HashSet<Guid>())
        {
        }

        /// <param name="earlierPendingIds">
        /// The previews that were open before this turn ran a tool, approved or not. A write of the turn that the store
        /// hands one of them did not create it, so the turn never withdraws or cancels it.
        /// </param>
        public ToolExecutionAccumulator(IReadOnlySet<Guid> earlierPendingIds) =>
            Previews = new TurnPreviewLedger(this, earlierPendingIds);

        /// <summary>The previews of this turn and how each one closes.</summary>
        public TurnPreviewLedger Previews { get; }

        public ChatTurnState? Recording { get; init; }

        /// <summary>The path of the turn (<see cref="ChatContext.Policy"/>).</summary>
        public TurnPolicy Policy { get; init; } = TurnPolicy.Legacy;

        /// <summary>The change lists of the turn that failed to compile. The model gets two repair rounds.</summary>
        public int FailedChangeLists { get; set; }

        /// <summary>A change list of the turn was refused because its deletes did not fit the number that the person named.</summary>
        public bool RefusedDeleteCount { get; set; }

        /// <summary>The error codes of the last failed change list, which decide what a turn with nothing held says.</summary>
        public IReadOnlyList<string?> ListErrorCodes { get; set; } = [];

        /// <summary>
        /// The records (with their hierarchy) that an issued <c>ask</c> of this turn named, or that a <c>repeated_decision</c>
        /// refusal named. A question refused as <c>preview_asks_approval</c>, or an <c>ask</c> that failed before it issued a
        /// card, does not count.
        /// </summary>
        public HashSet<Guid> AskedRecords { get; } = [];

        /// <summary>The records that <c>ask_needed</c> refused once in this turn. A second change on them runs.</summary>
        public HashSet<Guid> AskNeededRefused { get; } = [];

        /// <summary>The records that <c>record_not_named</c> refused once in this turn. A second change on them runs.</summary>
        public HashSet<Guid> UnnamedRecordsRefused { get; } = [];
        public HashSet<Guid> ExistingTitlesRefused { get; } = [];

        /// <summary>True after the turn refused a second new habit for a word that says how often the first one repeats.</summary>
        public bool DailyWordRefused { get; set; }

        /// <summary>The habits whose question got a summary of several days, or a write, that the turn refused once.</summary>
        public HashSet<Guid> OneHabitSummariesRefused { get; } = [];

        /// <summary>The refused <c>ask</c> calls of this turn, keyed by refusal code and sorted target record ids.</summary>
        public AskRefusalLedger AskRefusals { get; } = new();

        /// <summary>The same-title records whose split <c>check_split</c> returned once in this turn. The next list on them is held.</summary>
        public HashSet<Guid> CheckedSplits { get; } = [];

        /// <summary>The changes of the last incomplete change list, which the next list takes when it leaves them out.</summary>
        public IReadOnlyList<ProposedChange> KeptChanges { get; set; } = [];

        /// <summary>
        /// The actions that a refused change list of the turn named and no list of the turn held yet. The next list holds a
        /// change of each of them, or it is refused as well.
        /// </summary>
        public IReadOnlyList<string> OwedActions { get; set; } = [];

        /// <summary>The turn returned a change list once because it only lacked an action. The next one is a failed list.</summary>
        public bool MissingActionReturned { get; set; }

        /// <summary>The log calls that name only habits that are already logged on their date, so they hold no preview.</summary>
        public HashSet<string> AlreadyLoggedCallIds { get; } = new(StringComparer.Ordinal);

        /// <summary>The questions of this turn that <c>items_already_named</c> refused.</summary>
        public int NamedItemsRefusals { get; set; }

        /// <summary>True after the turn refused a change list that left out habits that the message counts and names.</summary>
        public bool MissingRecordsRefused { get; set; }

        /// <summary>The last refused <c>ask</c> of the turn that a records card of the server can stand for.</summary>
        public AiToolCall? RefusedAsk { get; set; }

        /// <summary>
        /// A valid card that the server refused, so the model would prepare the change in its place. A card that asks for
        /// items that the request already names (<c>OnlyForNoReply</c>) takes the place of an empty reply only.
        /// </summary>
        public (AiToolCall Call, AiBlockDefinition Definition, User? User, bool OnlyForNoReply)? HeldAsk { get; set; }

        /// <summary>The changes of each refused list of the turn.</summary>
        public List<ProposedChange> RefusedChanges { get; } = [];

        /// <summary>The last change list of the turn failed, so the turn holds no preview of it.</summary>
        public bool ChangesNotPrepared { get; set; }

        /// <summary>A write of a refused change list failed with no code or with a server error, so the fault is ours.</summary>
        public bool ServerFailedWrite { get; set; }

        public SemaphoreSlim PlanGate => _toolStepGate;
        public IReadOnlyList<Orbit.Domain.Entities.Habit> Habits { get; set; } = [];
        public IReadOnlyList<Orbit.Domain.Entities.Habit> AllHabits { get; set; } = [];
        public bool HasMutationContext { get; set; }
        public bool RequestNotPrepared { get; set; }
        /// <summary>The answer of a turn that stops on a failed write, which a composed reply shows beside its cards.</summary>
        public string? FailedWriteAnswer { get; set; }
        public bool RequiresCreationProposal { get; set; }
        public bool RequiresExistingParent { get; init; }
        public IReadOnlyList<HabitHeadingParents.Heading> ParentHeadings { get; init; } = [];
        public HashSet<(Guid? ParentId, string Name)> ProposedHabitNames { get; } = [];
        public Dictionary<(Guid? ParentId, string Name), string> PendingHabitNames { get; } = [];
        public bool IsTaggingIntent { get; init; }
        public HashSet<string> ExistingDuplicateNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PendingDuplicateNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> BlockedReplacementNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string[]> AmbiguousHabitNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> InvalidCalls { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The typed errors of the calls that resolved to no write because a habit name or filter matched no habit or several, by call id.
        /// </summary>
        public Dictionary<string, List<ChangeError>> UnresolvedCalls { get; } = new(StringComparer.Ordinal);

        /// <summary>The creates whose every title another preview of the turn or an earlier waiting preview already holds, so they need no change.</summary>
        public HashSet<string> RepeatedTitleCallIds { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Starts the resolution of one change-list round. The reasons by call id are of the round alone, because the model can reuse
        /// a call id. A round that holds changes also drops the names of the earlier round, so the question of the turn names only
        /// the names of the last list.
        /// </summary>
        public void ClearRoundResolution(bool hasChanges)
        {
            UnresolvedCalls.Clear();
            RepeatedTitleCallIds.Clear();
            if (!hasChanges)
                return;
            MissingHabitNames.Clear();
            AmbiguousHabitNames.Clear();
        }

        public HashSet<string> MissingHabitNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PreviewedCalls { get; } = new(StringComparer.Ordinal);
        public HashSet<string> MergedCallIds { get; } = new(StringComparer.Ordinal);
        public List<AiToolCall> PreviousWriteCalls { get; } = [];

        /// <summary>The kinds that went over <see cref="ChatTurnLimits.MaxItemsPerKind"/>: the model sends the rest in a second call.</summary>
        public HashSet<string> CappedKinds { get; } = new(StringComparer.Ordinal);
        internal List<CorrectionOccurrence> CorrectionOccurrences { get; } = [];

        /// <summary>
        /// The writes that a guard of the handler turned down with no operation result. The end of the tool loop compares
        /// them with <see cref="PreparedWrites"/>.
        /// </summary>
        internal List<CorrectionOccurrence> RefusedWrites { get; } = [];

        /// <summary>The writes of the turn that prepared a preview or ran, in every round.</summary>
        internal List<CorrectionOccurrence> PreparedWrites { get; } = [];
        public Dictionary<Guid, (string ToolName, PendingAgentOperation Preview)> PendingWriteCalls { get; } = [];

        public DateTime? AnsweredAtUtc { get; init; }
        public ChatEvalTraceCollector? EvalTrace { get; init; }
        public List<ActionResult> CommittedActions { get; } = [];
        public List<PendingAgentOperation> CommittedPendingOperations { get; } = [];

        public ChatBlockPart? AskBlock { get; set; }
        public int AskAttempts { get; set; }
        public bool CanRetryAsk { get; set; }
        public bool HasSuccessfulSelectionRead { get; set; }
        public bool HasSuccessfulAccountRead { get; set; }
        public Dictionary<string, HabitSetupDraft> MissingHabitDrafts { get; } = new(StringComparer.Ordinal);
        public OrderedDictionary<string, HabitListCardItem> ReadHabitItems { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<Guid> AnsweredTargetIds { get; } = [];

        /// <summary>The records that the answered choice selected, a part of <see cref="AnsweredTargetIds"/>.</summary>
        public HashSet<Guid> ChosenTargetIds { get; } = [];
        public HabitSelectionCandidates? PendingSelection { get; set; }
        public List<HabitSelectionCandidates> SelectionCandidates { get; } = [];
        public bool HasBudgetRecovery { get; set; }
        public bool IsPreviewDiscussion { get; set; }
        public string? PreviewDiscussionText { get; private set; }

        public void CapturePreviewDiscussionText(string? text)
        {
            if (IsPreviewDiscussion && !string.IsNullOrWhiteSpace(text))
                PreviewDiscussionText ??= text;
        }

        public List<ActionResult> ActionResults { get; } = [];
        public List<AgentOperationResult> OperationResults { get; } = [];
        public Dictionary<string, QueryReadBlock> QueryReads { get; } = new(StringComparer.Ordinal);
        public Dictionary<Guid, string> ReadOfferIntents { get; } = [];
        public List<PendingAgentOperation> PendingOperations { get; } = [];

        /// <summary>Puts a card back in the answer, after the turn took it out to close it.</summary>
        public void KeepPendingOperation(string toolName, PendingAgentOperation pending)
        {
            _supersededPendingIds.Remove(pending.Id);
            PendingWriteCalls[pending.Id] = (toolName, pending);
            PendingOperations.RemoveAll(item => item.Id == pending.Id);
            if (pending.ChangeTargetCount != 0 && pending.Items is not { Count: 0 })
                PendingOperations.Add(pending);
        }

        public List<AgentPolicyDenial> PolicyDenials { get; } = [];
        public List<AiToolCallResult> ToolResults { get; } = [];
        public List<IReadOnlyList<AiToolCall>> CompositionRounds { get; } = [];

        /// <summary>
        /// Distinct names of every tool invoked this turn, used to decide whether the turn is safe to
        /// serve from the shared FAQ cache (only static, user-data-free tools may have run).
        /// </summary>
        public IReadOnlyCollection<string> CalledToolNames => _calledToolNames;

        public async Task EmitToolStepAsync(string domain, string access, Func<ChatStreamEvent, Task> streamSink)
        {
            await _toolStepGate.WaitAsync();
            try
            {
                if (_seenToolSteps.Add((domain, access)))
                    await streamSink(ChatStreamEvent.Step(domain, access));
            }
            finally
            {
                _toolStepGate.Release();
            }
        }

        /// <summary>
        /// App surface IDs (e.g. "today", "gamification") surfaced by read-only tools such as
        /// describe_feature, deduplicated in first-seen order. The client maps these to deep links.
        /// </summary>
        public IReadOnlyList<string> RelatedSurfaces => _relatedSurfaces;

        public void AddRelatedSurface(string? surface)
        {
            if (surface is not null && _seenRelatedSurfaces.Add(surface))
                _relatedSurfaces.Add(surface);
        }

        public T? LastSuccessfulPayload<T>(string toolName, Func<T, bool>? predicate = null) where T : class =>
            OperationResults.LastOrDefault(operation => operation.OperationId == toolName
                && operation.Status == AgentOperationStatus.Succeeded && operation.Payload is T payload
                && (predicate is null || predicate(payload)))?.Payload as T;

        public AgentOperationResult? LastSuccessfulOperation(string toolName) =>
            OperationResults.LastOrDefault(operation => operation.OperationId == toolName
                && operation.Status == AgentOperationStatus.Succeeded);

        public void SanitizeFailedActions(string error)
        {
            for (var index = 0; index < ActionResults.Count; index++)
            {
                if (ActionResults[index].Status == ActionStatus.Failed)
                    ActionResults[index] = ActionResults[index] with
                    {
                        Error = error,
                        MessageKey = "chat.toolResult.toolFailure",
                        Params = new()
                    };
            }
        }

        public void Add(
            string toolName,
            ActionResult? actionResult,
            AgentOperationResult? operationResult,
            AgentPolicyDenial? policyDenial,
            PendingAgentOperation? pendingOperation)
        {
            _calledToolNames.Add(toolName);
            if ((pendingOperation?.Id ?? operationResult?.PendingOperationId) is { } pendingId
                && operationResult is not null && !_reportedPendingOutcomes.Add((pendingId, operationResult.Status)))
                return;

            if (actionResult is not null)
                ActionResults.Add(actionResult);

            if (operationResult is not null)
            {
                OperationResults.Add(operationResult);
                CollectRelatedSurfaces(operationResult);
            }

            if (policyDenial is not null)
                PolicyDenials.Add(policyDenial);

            if (pendingOperation is not null && !_supersededPendingIds.Contains(pendingOperation.Id))
            {
                PendingOperations.RemoveAll(item => item.Id == pendingOperation.Id);
                if (pendingOperation.ChangeTargetCount != 0 && pendingOperation.Items is not { Count: 0 })
                    PendingOperations.Add(pendingOperation);
            }
        }

        public void SupersedePendingOperation(Guid id)
        {
            _supersededPendingIds.Add(id);
            PendingWriteCalls.Remove(id);
            PendingOperations.RemoveAll(item => item.Id == id);
            CommittedPendingOperations.RemoveAll(item => item.Id == id);
        }

        private void CollectRelatedSurfaces(AgentOperationResult operationResult)
        {
            if (operationResult.Status != AgentOperationStatus.Succeeded)
                return;

            foreach (var surface in ExtractRelatedSurfaces(operationResult.Payload).Where(_seenRelatedSurfaces.Add))
                _relatedSurfaces.Add(surface);
        }
    }

    /// <summary>
    /// Reads the optional "related_surfaces" string array from a tool's anonymous payload
    /// (e.g. describe_feature) by round-tripping it through JSON. Returns an empty sequence
    /// when the payload is null, not an object, or carries no usable surface IDs.
    /// </summary>
    private static List<string> ExtractRelatedSurfaces(object? payload)
    {
        if (payload is null)
            return [];

        JsonElement element;
        try
        {
            element = JsonSerializer.SerializeToElement(payload);
        }
        catch (NotSupportedException)
        {
            return [];
        }

        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("related_surfaces", out var surfaces)
            || surfaces.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return surfaces
            .EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToList();
    }
}
