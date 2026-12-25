using Microsoft.EntityFrameworkCore;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Goals.Services;

public readonly record struct GoalCompletionUpdate(
    Guid GoalId,
    string Title,
    decimal CurrentValue,
    decimal TargetValue,
    bool JustCompleted);

public sealed record DerivedGoalPreferences(int WeekStartDay, TimeZoneInfo TimeZone);

public interface IGoalCompletionService
{
    Task SaveCompletedGoalAsync(
        Guid userId,
        Guid goalId,
        CancellationToken cancellationToken = default);

    Task SaveCompletedGoalsAsync(
        Guid userId,
        IReadOnlyCollection<Guid> goalIds,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GoalCompletionUpdate>> SyncDerivedGoalsAsync(
        Guid userId,
        IReadOnlyCollection<Guid> goalIds,
        DateOnly userToday,
        bool passiveSync = false,
        CancellationToken cancellationToken = default,
        DerivedGoalPreferences? preferences = null);
}

public sealed class GoalCompletionService(
    IGenericRepository<Goal> goalRepository,
    IGamificationService gamificationService,
    IUnitOfWork unitOfWork,
    IUserDateService userDateService) : IGoalCompletionService
{
    public Task SaveCompletedGoalAsync(
        Guid userId,
        Guid goalId,
        CancellationToken cancellationToken = default)
    {
        return unitOfWork.ExecuteInTransactionAsync(async transactionToken =>
        {
            await unitOfWork.SaveChangesAsync(transactionToken);
            await AwardCompletedGoalAsync(userId, goalId, transactionToken);
        }, cancellationToken);
    }

    public Task SaveCompletedGoalsAsync(
        Guid userId,
        IReadOnlyCollection<Guid> goalIds,
        CancellationToken cancellationToken = default)
    {
        return unitOfWork.ExecuteInTransactionAsync(async transactionToken =>
        {
            await unitOfWork.SaveChangesAsync(transactionToken);
            var goals = await goalRepository.FindTrackedAsync(
                g => goalIds.Contains(g.Id) && g.UserId == userId,
                transactionToken);
            foreach (var goal in goals)
            {
                if (goal.Status != GoalStatus.Completed)
                    throw new InvalidOperationException($"Goal {goal.Id} was not persisted as completed before its rewards were processed.");
                await gamificationService.ProcessGoalCompleted(userId, goal.Id, transactionToken);
            }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<GoalCompletionUpdate>> SyncDerivedGoalsAsync(
        Guid userId,
        IReadOnlyCollection<Guid> goalIds,
        DateOnly userToday,
        bool passiveSync = false,
        CancellationToken cancellationToken = default,
        DerivedGoalPreferences? preferences = null)
    {
        ArgumentNullException.ThrowIfNull(goalIds);
        var candidateIds = goalIds.Distinct().ToList();
        if (passiveSync && candidateIds.Count == 0)
            return [];
        var weekStartDay = candidateIds.Count == 0
            ? 1
            : preferences?.WeekStartDay ?? await userDateService.GetUserWeekStartDayAsync(userId, cancellationToken);
        if (passiveSync)
            return await SyncDerivedBatchAsync(userId, candidateIds, userToday,
                weekStartDay, true, preferences?.TimeZone, cancellationToken);
        if (candidateIds.Count == 0)
        {
            await unitOfWork.ExecuteInTransactionAsync(async transactionToken =>
            {
                await unitOfWork.SaveChangesAsync(transactionToken);
            }, cancellationToken);
            return [];
        }
        return await unitOfWork.ExecuteInTransactionAsync<IReadOnlyList<GoalCompletionUpdate>>(async transactionToken =>
        {
            await unitOfWork.AcquireUserRowLockAsync(userId, transactionToken);
            await unitOfWork.SaveChangesAsync(transactionToken);
            return await SyncDerivedBatchAsync(userId, candidateIds, userToday, weekStartDay, passiveSync, preferences?.TimeZone, transactionToken);
        }, cancellationToken);
    }

    private async Task<IReadOnlyList<GoalCompletionUpdate>> SyncDerivedBatchAsync(
        Guid userId,
        IReadOnlyCollection<Guid> candidateIds,
        DateOnly userToday,
        int weekStartDay,
        bool passiveSync,
        TimeZoneInfo? preferredTimeZone,
        CancellationToken cancellationToken)
    {
        var streakLogCutoff = HabitMetricsCalculator.GetStreakLogCutoff(userToday);
        var candidates = await goalRepository.FindAsync(
            goal => candidateIds.Contains(goal.Id) && goal.UserId == userId,
            query => query.Include(goal => goal.Habits),
            cancellationToken);
        await LoadStreakLogsAsync(candidates, streakLogCutoff, cancellationToken);
        var standardIds = candidates.Where(goal => goal.Type == GoalType.Standard)
            .Select(goal => goal.Id).ToList();
        var standardCounts = await GoalStandardCompletionReader.ReadCountsAsync(
            goalRepository, userId, standardIds, cancellationToken);
        var timeZone = preferredTimeZone ?? (passiveSync
            ? await userDateService.GetUserTimeZoneAsync(userId, cancellationToken)
            : TimeZoneInfo.Utc);
        var snapshots = candidates
            .Select(goal => CreateSnapshot(
                goal, userToday, weekStartDay, passiveSync, standardCounts.GetValueOrDefault(goal.Id), timeZone))
            .Where(snapshot => snapshot.HasValue)
            .Select(snapshot => snapshot!.Value)
            .ToList();

        var updates = new List<GoalCompletionUpdate>(snapshots.Count);
        var progressOnlySnapshots = snapshots.Where(snapshot => !snapshot.WillComplete).ToList();
        if (progressOnlySnapshots.Count > 0)
        {
            updates.AddRange(await SyncProgressOnlyBatchAsync(
                userId,
                progressOnlySnapshots,
                cancellationToken));
        }

        foreach (var snapshot in snapshots.Where(snapshot => snapshot.WillComplete))
        {
            var update = await SyncCandidateAsync(userId, snapshot, cancellationToken);
            if (update.HasValue)
                updates.Add(update.Value);
        }

        return updates;
    }

    private sealed record StreakLogRow(Guid Id, Guid HabitId, DateOnly Date, decimal Value);

    /// <summary>Only an active streak goal reads the log days of its habits. A standard goal gets its value from a count.</summary>
    private async Task LoadStreakLogsAsync(
        IReadOnlyList<Goal> candidates, DateOnly from, CancellationToken cancellationToken)
    {
        var streakGoals = candidates
            .Where(goal => goal.Type == GoalType.Streak && goal.Status == GoalStatus.Active && goal.Habits.Count > 0)
            .ToList();
        if (streakGoals.Count == 0)
            return;

        var goalIds = streakGoals.Select(goal => goal.Id).ToList();
        var rows = await goalRepository.ProjectAsync(
            goal => goalIds.Contains(goal.Id),
            query => query.SelectMany(goal => goal.Habits)
                .SelectMany(habit => habit.Logs.Where(log => log.Date >= from))
                .Select(log => new StreakLogRow(log.Id, log.HabitId, log.Date, log.Value)).Distinct(),
            cancellationToken);
        var logsByHabit = rows.ToLookup(row => row.HabitId, row => HabitLog.FromSummaryRead(row.HabitId, row.Date, row.Value));
        foreach (var habit in streakGoals.SelectMany(goal => goal.Habits))
            habit.LoadScheduleLogsForRead(logsByHabit[habit.Id]);
    }

    private readonly record struct DerivedGoalSnapshot(
        Guid GoalId,
        GoalType Type,
        decimal CurrentValue,
        bool ResetStreak,
        bool WillComplete,
        DateTime GoalUpdatedAtUtc);

    private static DerivedGoalSnapshot? CreateSnapshot(
        Goal goal,
        DateOnly userToday,
        int weekStartDay,
        bool passiveSync,
        int standardCompletionCount,
        TimeZoneInfo timeZone)
    {
        if (goal.Status != GoalStatus.Active)
            return null;

        if (goal.Type == GoalType.Standard)
        {
            if (!goal.HasActiveLinkedHabits)
                return null;

            var completionCount = standardCompletionCount;
            if (passiveSync && completionCount == goal.CurrentValue && completionCount < goal.TargetValue)
                return null;

            return new DerivedGoalSnapshot(
                goal.Id,
                goal.Type,
                completionCount,
                ResetStreak: false,
                WillComplete: completionCount >= goal.TargetValue,
                goal.UpdatedAtUtc);
        }

        if (passiveSync && !GoalStreakSyncService.NeedsPassiveSync(goal, userToday, timeZone))
            return null;

        if (!goal.HasActiveLinkedHabits)
        {
            var shouldReset = goal.CurrentValue != 0 || (!passiveSync && goal.StreakSyncedAtUtc is not null);
            return shouldReset
                ? new DerivedGoalSnapshot(
                    goal.Id,
                    goal.Type,
                    CurrentValue: 0,
                    ResetStreak: true,
                    WillComplete: false,
                    goal.UpdatedAtUtc)
                : null;
        }

        var currentStreak = GoalStreakSyncService.CalculateCurrentStreak(goal, userToday, weekStartDay);
        return currentStreak.HasValue
            ? new DerivedGoalSnapshot(
                goal.Id,
                goal.Type,
                currentStreak.Value,
                ResetStreak: false,
                WillComplete: currentStreak.Value >= goal.TargetValue,
                goal.UpdatedAtUtc)
            : null;
    }

    private Task<IReadOnlyList<GoalCompletionUpdate>> SyncProgressOnlyBatchAsync(
        Guid userId,
        IReadOnlyCollection<DerivedGoalSnapshot> snapshots,
        CancellationToken cancellationToken)
    {
        return unitOfWork.ExecuteInTransactionAsync<IReadOnlyList<GoalCompletionUpdate>>(async transactionToken =>
        {
            await unitOfWork.AcquireUserRowLockAsync(userId, transactionToken);
            var snapshotById = snapshots.ToDictionary(snapshot => snapshot.GoalId);
            var goalIds = snapshotById.Keys.ToList();
            var goals = await goalRepository.FindTrackedAsync(
                goal => goalIds.Contains(goal.Id) && goal.UserId == userId,
                query => query.Include(goal => goal.Habits),
                transactionToken);
            var updates = new List<GoalCompletionUpdate>(goals.Count);

            foreach (var goal in goals)
            {
                var snapshot = snapshotById[goal.Id];
                if (goal.Status != GoalStatus.Active || goal.UpdatedAtUtc != snapshot.GoalUpdatedAtUtc)
                    continue;

                var outcome = ApplySnapshot(goal, snapshot);
                if (!outcome.Synced)
                    continue;

                updates.Add(new GoalCompletionUpdate(
                    goal.Id,
                    goal.Title,
                    goal.CurrentValue,
                    goal.TargetValue,
                    outcome.JustCompleted));
            }

            if (updates.Count > 0)
                await unitOfWork.SaveChangesAsync(transactionToken);

            return updates;
        }, cancellationToken);
    }

    private Task<GoalCompletionUpdate?> SyncCandidateAsync(
        Guid userId,
        DerivedGoalSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        return unitOfWork.ExecuteInTransactionAsync<GoalCompletionUpdate?>(async transactionToken =>
        {
            await unitOfWork.AcquireUserRowLockAsync(userId, transactionToken);
            var goal = await goalRepository.FindOneTrackedAsync(
                candidate => candidate.Id == snapshot.GoalId && candidate.UserId == userId,
                snapshot.Type == GoalType.Standard ? query => query.Include(candidate => candidate.Habits) : null,
                transactionToken);
            if (goal is null)
                return null;

            if (goal.UpdatedAtUtc != snapshot.GoalUpdatedAtUtc)
                return null;

            if (goal.Status == GoalStatus.Completed)
            {
                return new GoalCompletionUpdate(
                    goal.Id,
                    goal.Title,
                    goal.CurrentValue,
                    goal.TargetValue,
                    JustCompleted: false);
            }

            var outcome = ApplySnapshot(goal, snapshot);
            if (!outcome.Synced)
                return null;

            var update = new GoalCompletionUpdate(
                goal.Id,
                goal.Title,
                goal.CurrentValue,
                goal.TargetValue,
                outcome.JustCompleted);

            await unitOfWork.SaveChangesAsync(transactionToken);
            if (outcome.JustCompleted)
                await AwardCompletedGoalAsync(userId, goal.Id, transactionToken);

            return update;
        }, cancellationToken);
    }

    private static GoalProgressSyncOutcome ApplySnapshot(Goal goal, DerivedGoalSnapshot snapshot)
    {
        if (snapshot.ResetStreak)
            return new GoalProgressSyncOutcome(goal.ResetStreakProgress(), JustCompleted: false);

        var result = snapshot.Type == GoalType.Streak
            ? goal.SyncStreakProgress((int)snapshot.CurrentValue)
            : goal.SyncStandardProgress((int)snapshot.CurrentValue);
        return new GoalProgressSyncOutcome(result.IsSuccess, result.IsSuccess && result.Value);
    }

    private async Task AwardCompletedGoalAsync(Guid userId, Guid goalId, CancellationToken cancellationToken)
    {
        var goal = await goalRepository.FindOneTrackedAsync(
            g => g.Id == goalId && g.UserId == userId,
            cancellationToken: cancellationToken);
        if (goal?.Status != GoalStatus.Completed)
            throw new InvalidOperationException($"Goal {goalId} was not persisted as completed before its rewards were processed.");

        await gamificationService.ProcessGoalCompleted(userId, goalId, cancellationToken);
    }
}
