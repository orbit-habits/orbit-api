namespace Orbit.Application.Chat.Commands;

/// <summary>The refusal code and sorted target record ids of one refused <c>ask</c> on the <c>ai_change_plan</c> path.</summary>
internal readonly record struct AskRefusalKey(string Code, string SortedTargetIds)
{
    public static AskRefusalKey Create(string code, IEnumerable<Guid> targetIds) =>
        new(code, string.Join(',', targetIds.Distinct().Order()));
}

/// <summary>
/// Tracks refused <c>ask</c> calls on the <c>ai_change_plan</c> path by the question that each refusal turned down, and
/// keeps answered-decision refusal targets until a later round issues a question.
/// </summary>
internal sealed class AskRefusalLedger
{
    public const string PreviewAsksApproval = "preview_asks_approval";
    public const string RepeatedDecision = "repeated_decision";

    private readonly HashSet<AskRefusalKey> _settled = [];
    private readonly HashSet<Guid> _answeredTargets = [];

    public bool Refused(AskRefusalKey key) => _settled.Contains(key);

    public bool HasAnsweredRefusal => _answeredTargets.Count > 0;

    public bool TryRefuse(AskRefusalKey key, IEnumerable<Guid> targetIds)
    {
        if (Refused(key))
            return false;
        _settled.Add(key);
        if (key.Code == RepeatedDecision)
            _answeredTargets.UnionWith(targetIds);
        return true;
    }

    public void RecordAnsweredDecision(IEnumerable<Guid> targetIds) => _answeredTargets.UnionWith(targetIds);

    public void ClearAnsweredRefusals() => _answeredTargets.Clear();
}
