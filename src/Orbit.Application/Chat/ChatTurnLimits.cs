namespace Orbit.Application.Chat;

public static class ChatTurnLimits
{
    public const int MaxToolIterations = 5;
    public const int MaxChangeListRepairs = 2;
    public const int MaxReadCallsPerRound = 4;
    public const int MaxPendingPreviews = 3;

    /// <summary>The most records that one write call of one kind holds in a turn: <see cref="Common.AppConstants.MaxBulkOperationSize"/>.</summary>
    public const int MaxItemsPerKind = Common.AppConstants.MaxBulkOperationSize;

    public const int MaxPromptTags = 50;
    public const int MaxPromptGoals = 50;

    /// <summary>
    /// Budgets the initial completion, each round's parallel AI tools and continuation,
    /// and a transaction allowance for every phase.
    /// </summary>
    public static TimeSpan BlockAnswerTimeout(TimeSpan completionTimeout, TimeSpan transactionTimeout) =>
        (1 + 2 * MaxToolIterations) * (completionTimeout + transactionTimeout);
}
