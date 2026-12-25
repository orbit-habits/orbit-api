using System.Globalization;
using Orbit.Domain.Entities;
using Orbit.Application.Goals.Services;

namespace Orbit.Application.Chat;

public record GoalListCard(IReadOnlyList<GoalListCardItem> Items,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SourceRevision = null) : ReadBlockCard
{
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<Guid, string>? OfferTracking { get; init; }
}

public record GoalListCardItem(
    string Id,
    string Title,
    decimal Current,
    decimal Target,
    string Unit,
    string? Deadline,
    string? TrackingStatus = null,
    decimal? ProgressPercentage = null,
    string? ProjectedCompletionDate = null,
    int? DaysToDeadline = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Status = null,
    IReadOnlyList<Orbit.Application.Goals.Queries.LinkedHabitDto>? LinkedHabits = null);

public static partial class GoalListCardBuilder
{
    public static GoalListCard Build(
        IReadOnlyList<Goal> activeGoals, DateOnly? userToday = null,
        int weekStartDay = 1, bool includeProjections = true, TimeZoneInfo? timeZone = null)
    {
        var items = activeGoals
            .OrderBy(goal => goal.Position)
            .Select(goal => BuildItem(goal, userToday, weekStartDay, includeProjections, timeZone))
            .ToList();
        return new GoalListCard(items);
    }

    private static GoalListCardItem BuildItem(
        Goal goal, DateOnly? userToday, int weekStartDay, bool includeProjections, TimeZoneInfo? timeZone)
    {
        var metrics = includeProjections && userToday.HasValue && goal.Deadline.HasValue
            && goal.Habits.Count > 0
            ? GoalMetricsCalculator.Calculate(goal, userToday.Value, weekStartDay, timeZone)
            : null;
        return new GoalListCardItem(
            goal.Id.ToString(), goal.Title, goal.CurrentValue, goal.TargetValue, goal.Unit,
            goal.Deadline?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            metrics?.TrackingStatus,
            goal.CurrentValue > 0 ? metrics?.ProgressPercentage : null,
            metrics?.ProjectedCompletionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            metrics?.DaysToDeadline, goal.Status.ToString(),
            goal.Habits.Select(h => new Orbit.Application.Goals.Queries.LinkedHabitDto(h.Id, h.Title)).ToList());
    }

    public static GoalListCard WithoutProjections(GoalListCard card) =>
        card with
        {
            Items = card.Items.Select(item => item with
            {
                TrackingStatus = null,
                ProgressPercentage = null,
                ProjectedCompletionDate = null,
                DaysToDeadline = null
            }).ToList()
        };
}
