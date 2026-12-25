using Orbit.Domain.Enums;
using Orbit.Domain.ValueObjects;

namespace Orbit.Api.Controllers;

public partial class HabitsController
{
    public record CreateHabitRequest(
        string Title,
        string? Description,
        FrequencyUnit? FrequencyUnit,
        int? FrequencyQuantity,
        IReadOnlyList<System.DayOfWeek>? Days = null,
        bool IsBadHabit = false,
        IReadOnlyList<string>? SubHabits = null,
        DateOnly? DueDate = null,
        TimeOnly? DueTime = null,
        TimeOnly? DueEndTime = null,
        bool ReminderEnabled = false,
        IReadOnlyList<int>? ReminderTimes = null,
        IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
        bool SlipAlertEnabled = false,
        IReadOnlyList<Guid>? TagIds = null,
        IReadOnlyList<ChecklistItem>? ChecklistItems = null,
        bool IsGeneral = false,
        DateOnly? EndDate = null,
        bool IsFlexible = false,
        IReadOnlyList<Guid>? GoalIds = null,
        string? Emoji = null,
        int? IntervalWeeks = null,
        IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
        DateOnly? StartDate = null,
        RepeatReminderOptions? RepeatReminder = null,
        IReadOnlyList<int>? MonthDays = null);

    public record UpdateHabitRequest(
        string Title,
        string? Description,
        FrequencyUnit? FrequencyUnit,
        int? FrequencyQuantity,
        IReadOnlyList<System.DayOfWeek>? Days = null,
        bool IsBadHabit = false,
        DateOnly? DueDate = null,
        TimeOnly? DueTime = null,
        TimeOnly? DueEndTime = null,
        bool? ReminderEnabled = null,
        IReadOnlyList<int>? ReminderTimes = null,
        IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
        bool? SlipAlertEnabled = null,
        IReadOnlyList<ChecklistItem>? ChecklistItems = null,
        bool? IsGeneral = null,
        DateOnly? EndDate = null,
        bool? ClearEndDate = null,
        bool? IsFlexible = null,
        IReadOnlyList<Guid>? GoalIds = null,
        string? Emoji = null,
        int? IntervalWeeks = null,
        IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
        DateOnly? StartDate = null,
        IReadOnlyList<Guid>? TagIds = null,
        Guid? ParentId = null,
        bool? ClearParent = null,
        RepeatReminderOptions? RepeatReminder = null,
        bool ClearRepeatReminder = false,
        IReadOnlyList<int>? MonthDays = null);

    public record UpdateChecklistRequest(IReadOnlyList<ChecklistItem> ChecklistItems);

    public record LogHabitRequest(DateOnly? Date = null, DateTime? TakenAtUtc = null, DateTime? ReminderAtUtc = null);

    public record SkipHabitRequest(DateOnly? Date = null, Guid? SkipId = null);

    public record BulkCreateHabitsRequest(
        IReadOnlyList<BulkHabitItemRequest> Habits,
        bool FromSyncReview = false);

    public record BulkHabitItemRequest(
        string Title,
        string? Description,
        FrequencyUnit? FrequencyUnit,
        int? FrequencyQuantity,
        IReadOnlyList<System.DayOfWeek>? Days = null,
        bool IsBadHabit = false,
        DateOnly? DueDate = null,
        TimeOnly? DueTime = null,
        TimeOnly? DueEndTime = null,
        bool ReminderEnabled = false,
        IReadOnlyList<int>? ReminderTimes = null,
        IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
        IReadOnlyList<BulkHabitItemRequest>? SubHabits = null,
        bool IsGeneral = false,
        DateOnly? EndDate = null,
        bool IsFlexible = false,
        IReadOnlyList<ChecklistItem>? ChecklistItems = null,
        string? GoogleEventId = null,
        string? Emoji = null,
        IReadOnlyList<string>? Tags = null,
        int? IntervalWeeks = null,
        IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
        RepeatReminderOptions? RepeatReminder = null,
        IReadOnlyList<int>? MonthDays = null,
        DateOnly? StartDate = null,
        bool SlipAlertEnabled = false);

    public record BulkMoveHabitParentRequest(IReadOnlyList<Guid> HabitIds, Guid? ParentId);

    public record BulkDeleteHabitsRequest(IReadOnlyList<Guid> HabitIds);

    /// <summary>
    /// One habit with its own changes. <c>Updates</c> holds the same fields as the <c>updates</c> of the AI tool, such as title,
    /// due_date, start_date and clear_fields. <c>TagIds</c> and <c>GoalIds</c> replace the links of the habit (an empty list clears
    /// them). <c>ParentHabitId</c> moves it under an existing habit and <c>ClearParent</c> makes it a top-level habit.
    /// </summary>
    public record BulkUpdateHabitItem(
        Guid HabitId,
        System.Text.Json.JsonElement Updates,
        IReadOnlyList<Guid>? TagIds = null,
        IReadOnlyList<Guid>? GoalIds = null,
        Guid? ParentHabitId = null,
        bool? ClearParent = null);
    public record BulkUpdateHabitsRequest(IReadOnlyList<BulkUpdateHabitItem> Items, bool RequireAll = false);
    public record BulkRestoreHabitsRequest(IReadOnlyList<Guid> HabitIds);

    public record BulkLogHabitItem(Guid HabitId, DateOnly? Date = null);
    public record BulkLogHabitsRequest(IReadOnlyList<BulkLogHabitItem> Items);

    public record BulkUnlogHabitItem(Guid HabitId, DateOnly? Date = null);
    public record BulkUnlogHabitsRequest(IReadOnlyList<BulkUnlogHabitItem> Items);

    public record BulkUndoSkipHabitItem(Guid HabitId, Guid SkipId);
    public record BulkUndoSkipHabitsRequest(IReadOnlyList<BulkUndoSkipHabitItem> Items);

    public record BulkSkipHabitItem(Guid HabitId, DateOnly? Date = null, Guid? SkipId = null, DateOnly? ToDate = null);
    public record BulkSkipHabitsRequest(IReadOnlyList<BulkSkipHabitItem> Items);

    public record ReorderHabitsRequest(IReadOnlyList<HabitPositionRequest> Positions);

    public record HabitPositionRequest(Guid HabitId, int Position);

    public record MoveHabitParentRequest(Guid? ParentId);

    public record GetHabitsFilterRequest
    {
        public DateOnly? DateFrom { get; init; }
        public DateOnly? DateTo { get; init; }
        public bool? IncludeOverdue { get; init; }
        public string? Search { get; init; }
        public string? FrequencyUnit { get; init; }
        public bool? IsCompleted { get; init; }
        public Guid[]? TagIds { get; init; }
        public bool? IsGeneral { get; init; }
        public int Page { get; init; } = 1;
        public int PageSize { get; init; } = 50;
        public bool? IncludeGeneral { get; init; }
    }

    public record CreateSubHabitRequest(
        string Title,
        string? Description = null,
        FrequencyUnit? FrequencyUnit = null,
        int? FrequencyQuantity = null,
        IReadOnlyList<System.DayOfWeek>? Days = null,
        bool IsBadHabit = false,
        DateOnly? DueDate = null,
        TimeOnly? DueTime = null,
        TimeOnly? DueEndTime = null,
        bool ReminderEnabled = false,
        IReadOnlyList<int>? ReminderTimes = null,
        IReadOnlyList<ScheduledReminderTime>? ScheduledReminders = null,
        bool SlipAlertEnabled = false,
        IReadOnlyList<ChecklistItem>? ChecklistItems = null,
        IReadOnlyList<Guid>? TagIds = null,
        DateOnly? EndDate = null,
        bool IsFlexible = false,
        string? Emoji = null,
        IReadOnlyList<RelativeReminderTime>? RelativeReminders = null,
        RepeatReminderOptions? RepeatReminder = null,
        IReadOnlyList<int>? MonthDays = null,
        int? IntervalWeeks = null,
        DateOnly? StartDate = null);

    public record LinkGoalsRequest(List<Guid> GoalIds);

    public record InterpretDateRequest(string Phrase, string Language);

    public record SuggestHabitSetupRequest(string Title, string Language = "en", string? Stage = null);

    public record ReadHabitPhraseRequest(string Phrase, string Language = "en");
}
