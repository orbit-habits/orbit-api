namespace Orbit.Application.Goals.Commands;

/// <summary>The status strings that a bulk goal call reports for each item.</summary>
public static class BulkGoalStatus
{
    public const string Success = "success";
    public const string NotFound = "not_found";
    public const string Invalid = "invalid";
}

public record BulkGoalItemResult(int Index, string Status, Guid? GoalId = null, string? Error = null)
{
    internal static BulkGoalItemResult Ok(int index, Guid goalId) => new(index, BulkGoalStatus.Success, goalId);

    internal static BulkGoalItemResult Missing(int index, Guid goalId) =>
        new(index, BulkGoalStatus.NotFound, goalId, Orbit.Application.Common.ErrorMessages.GoalNotFound.Message);

    internal static BulkGoalItemResult Rejected(int index, Guid? goalId, string? error) =>
        new(index, BulkGoalStatus.Invalid, goalId, error);
}

public record BulkGoalsResult(IReadOnlyList<BulkGoalItemResult> Results)
{
    public int AppliedCount => Results.Count(item => item.Status == BulkGoalStatus.Success);
}
