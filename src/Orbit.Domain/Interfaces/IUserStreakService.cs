using Orbit.Domain.Models;

namespace Orbit.Domain.Interfaces;

public interface IUserStreakService
{
    /// <summary>
    /// Reads the completion dates that the other methods accept. Pass them only while no other write can change them:
    /// in one read, or under the account lock with the new dates added.
    /// </summary>
    Task<StreakCompletionDates?> LoadCompletionDatesAsync(
        Guid userId, DateOnly userToday, CancellationToken cancellationToken = default);

    Task<UserStreakState?> CalculateAtAsync(Guid userId, DateOnly asOf, CancellationToken cancellationToken = default,
        StreakCompletionDates? completionDates = null);

    Task<IReadOnlyList<DateOnly>> GetRepairableGapDatesAsync(
        Guid userId,
        DateOnly userToday,
        CancellationToken cancellationToken = default,
        StreakCompletionDates? completionDates = null);

    Task<UserStreakState?> EvaluateGapRepairAsync(
        Guid userId,
        DateOnly userToday,
        IReadOnlyCollection<DateOnly> dates,
        CancellationToken cancellationToken = default);

    Task<UserStreakState?> RecalculateAsync(
        Guid userId,
        bool awardFreezeIfEligible = true,
        CancellationToken cancellationToken = default,
        StreakCompletionDates? completionDates = null);

    /// <summary>
    /// Computes the user's current streak from persisted data without changing tracked state.
    /// </summary>
    Task<UserStreakState?> CalculateAsync(
        Guid userId,
        CancellationToken cancellationToken = default,
        StreakCompletionDates? completionDates = null);

    /// <summary>
    /// Evaluates whether local yesterday can be repaired with one banked freeze without changing state.
    /// </summary>
    Task<StreakRepairEvaluation?> EvaluateRepairAsync(
        Guid userId,
        DateOnly userToday,
        DateOnly missedDate,
        CancellationToken cancellationToken = default,
        StreakCompletionDates? completionDates = null);
}
