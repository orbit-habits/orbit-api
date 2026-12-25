using System.Text.Json.Serialization;

namespace Orbit.Application.Chat;

public record HabitListCard(string Scope, IReadOnlyList<HabitListCardItem> Items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? Date = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Orbit.Domain.Models.ReadBlockMetadata? Read = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TotalCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceRevision = null) : ReadBlockCard
{
    [JsonIgnore]
    public IReadOnlySet<string> SkippedIds { get; init; } = new HashSet<string>();
}

public record HabitListCardItem(
    string Id,
    string Title,
    string? Emoji,
    int Depth,
    bool IsBadHabit,
    string Status,
    DateOnly? StartDate = null,
    Guid? ParentHabitId = null,
    string? ParentTitle = null,
    IReadOnlyList<Orbit.Application.Habits.Queries.HabitTagItem>? Tags = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsSkippedOnDate = null);

public static class HabitListCardBuilder
{
    public const string ScopeToday = "today";
    public const string ScopeAll = "all";

    public const string StatusToday = "today";
    public const string StatusOverdue = "overdue";
    public const string StatusGeneral = "general";
    public const string StatusNone = "none";
    public const string StatusDone = "done";
}
