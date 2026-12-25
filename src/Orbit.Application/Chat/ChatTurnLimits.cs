namespace Orbit.Application.Chat;

public static class ChatTurnLimits
{
    /// <summary>The most records that one write call of one kind holds in a turn: <see cref="Common.AppConstants.MaxBulkOperationSize"/>.</summary>
    public const int MaxItemsPerKind = Common.AppConstants.MaxBulkOperationSize;

    private const int BlockAnswerSteps = 11;

    /// <summary>
    /// How long the claim of an answered block holds. The turn of the answer stops at the same limit, so a second answer
    /// never starts while the first one still runs.
    /// </summary>
    public static TimeSpan BlockAnswerTimeout(TimeSpan completionTimeout, TimeSpan transactionTimeout) =>
        BlockAnswerSteps * (completionTimeout + transactionTimeout);
}
