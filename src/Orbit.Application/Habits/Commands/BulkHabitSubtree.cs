using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Application.Habits.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Habits.Commands;

internal static class BulkHabitSubtree
{
    private const string DefaultTagColor = "#7c3aed";
    private static readonly BulkHabitItemValidator RootValidator = new(isRoot: true);
    private static readonly BulkHabitItemValidator ChildValidator = new(isRoot: false);

    internal static Result CheckLimits(IReadOnlyList<BulkHabitItem> roots, int maxDepth = int.MaxValue)
    {
        if (roots.Count > AppConstants.MaxBulkOperationSize)
            return Result.Failure(ErrorCopy.English(ValidationErrorCodes.BulkCreateLimit), ValidationErrorCodes.BulkCreateLimit);
        var pending = new Stack<(BulkHabitItem Item, int Depth)>(roots.Select(root => (root, 0)));
        var count = 0;
        while (pending.TryPop(out var next))
        {
            count++;
            if (next.Depth >= maxDepth)
                return Result.Failure(ErrorMessages.MaxDepthReached.Format(maxDepth));
            var children = next.Item.SubHabits ?? [];
            if (children.Count > AppConstants.MaxSubHabits)
                return Result.Failure(ErrorCopy.English(ValidationErrorCodes.SubHabitLimit), ValidationErrorCodes.SubHabitLimit);
            if (count + pending.Count + children.Count > AppConstants.MaxBulkCreateNodes)
                return Result.Failure(ErrorCopy.English(ValidationErrorCodes.BulkCreateNodeLimit), ValidationErrorCodes.BulkCreateNodeLimit);
            foreach (var child in children)
                pending.Push((child, next.Depth + 1));
        }
        return Result.Success();
    }

    internal sealed record Node(
        Habit Habit, IReadOnlyList<Tag> Tags,
        IReadOnlyList<Guid> TagIds, IReadOnlyList<Guid> GoalIds);

    internal static Result<IReadOnlyList<Node>> Build(
        Guid userId, BulkHabitItem root, DateOnly today, int rootPosition, int maxDepth,
        CancellationToken ct, out string? field, Habit? anchor = null, int weekStartDay = 1)
    {
        field = null;
        var limits = CheckLimits([root], maxDepth);
        if (limits.IsFailure)
        {
            field = "SubHabits";
            return limits.PropagateError<IReadOnlyList<Node>>();
        }
        var nodes = new List<Node>();
        var pending = new Stack<(BulkHabitItem Item, Habit? Parent, int Position, int Depth)>();
        pending.Push((root, anchor, rootPosition, 0));
        while (pending.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            if (next.Depth >= maxDepth)
            {
                field = "SubHabits";
                return Result.Failure<IReadOnlyList<Node>>(ErrorMessages.MaxDepthReached.Format(maxDepth));
            }

            var habit = BuildHabit(userId, next.Item, next.Parent, today, next.Position, anchor is not null && next.Parent == anchor, weekStartDay);
            if (habit.IsFailure)
            {
                field = next.Parent is null ? DetermineField(habit.ErrorCode, habit.Error) : "SubHabits";
                return Failure(habit, next.Item, next.Parent);
            }

            var stored = OneTimeStartDate.Stored(habit.Value.Schedule, next.Item.StartDate, next.Item.DueDate);
            var validation = (next.Parent is null ? RootValidator : ChildValidator)
                .Validate(next.Item with { StartDate = stored.StartDate, DueDate = stored.DueDate });
            if (!validation.IsValid)
            {
                field = next.Parent is null ? validation.Errors[0].PropertyName : "SubHabits";
                return Failure(Result.Failure(validation.ToString(), validation.Errors[0].ErrorCode), next.Item, next.Parent);
            }

            var tags = new List<Tag>();
            foreach (var name in next.Item.Tags ?? [])
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                var tag = Tag.Create(userId, name, DefaultTagColor);
                if (tag.IsFailure)
                {
                    field = next.Parent is null ? "Tags" : "SubHabits";
                    return Failure(tag, next.Item, next.Parent);
                }
                tags.Add(tag.Value);
            }

            nodes.Add(new(habit.Value, tags, next.Item.TagIds ?? [], next.Item.GoalIds ?? []));
            var children = next.Item.SubHabits ?? [];
            for (var i = children.Count - 1; i >= 0; i--)
                pending.Push((children[i], habit.Value, i, next.Depth + 1));
        }

        return Result.Success<IReadOnlyList<Node>>(nodes);
    }

    private static Result<IReadOnlyList<Node>> Failure(Result failure, BulkHabitItem item, Habit? parent) =>
        parent is null ? failure.PropagateError<IReadOnlyList<Node>>() : SubHabitFailure(failure, item.Title);

    internal static Result<IReadOnlyList<Node>> SubHabitFailure(Result failure, string title) =>
        new(default, false, $"Sub-habit '{title}' failed: {failure.Error}", failure.ErrorCode, failure.ErrorArgs);

    private static Result<Habit> BuildHabit(
        Guid userId, BulkHabitItem item, Habit? parent, DateOnly today, int position, bool underExistingParent,
        int weekStartDay)
    {
        var inheritsCadence = !HasExplicitCadence(item) && item.InheritParentFrequency;
        var frequencyUnit = item.FrequencyUnit ?? (item.InheritParentFrequency ? parent?.FrequencyUnit : null);
        var frequencyQuantity = item.FrequencyQuantity ?? (item.InheritParentFrequency ? parent?.FrequencyQuantity : null);
        var days = item.Days;
        if (days is null && frequencyUnit == FrequencyUnit.Day && frequencyQuantity == 1)
            days = item.InheritParentFrequency && item.InheritParentDays ? parent?.Days.ToList() : null;

        var isBadHabit = IsBadHabit(item, parent, underExistingParent);
        var schedule = LegacyHabitSchedule.Resolve(parent is null ? item.IsGeneral : parent.Schedule == HabitSchedule.General, item.IsFlexible, frequencyUnit, frequencyQuantity, isBadHabit, days, item.IntervalWeeks);
        if (schedule.IsFailure)
            return schedule.PropagateError<Habit>();

        var (startDate, dueDate) = OneTimeStartDate.Stored(schedule.Value, item.StartDate, item.DueDate);

        var singleCreate = parent is null && item.SingleCreateSchedule;
        var initialDueDate = InitialDueDate(singleCreate, parent, today, (startDate, dueDate), days, underExistingParent);
        var created = Habit.Create(new HabitCreateParams(schedule.Value,
            userId, item.Title, frequencyUnit, frequencyQuantity,
            initialDueDate, item.Description,
            Emoji: item.Emoji,
            Days: days,
            IsBadHabit: isBadHabit,
            SlipAlertEnabled: item.SlipAlertEnabled,
            StartDate: startDate,
            DueTime: item.DueTime,
            DueEndTime: item.DueEndTime,
            ReminderEnabled: item.ReminderEnabled,
            ReminderTimes: item.ReminderTimes,
            ScheduledReminders: item.ScheduledReminders,
            RelativeReminders: item.RelativeReminders,
            RepeatReminder: item.RepeatReminder,
            EndDate: item.EndDate,
            ChecklistItems: item.ChecklistItems,
            ParentHabitId: parent?.Id,
            Position: position,
            GoogleEventId: item.GoogleEventId,
            IntervalWeeks: item.IntervalWeeks ?? (inheritsCadence ? parent?.IntervalWeeks : null),
            MonthDays: ResolveMonthDays(item, parent, inheritsCadence),
            WeekStartDay: weekStartDay));
        return created.IsFailure || !singleCreate || !startDate.HasValue ? created : CatchUp(created.Value, today, weekStartDay);
    }

    private static bool IsBadHabit(BulkHabitItem item, Habit? parent, bool underExistingParent) =>
        item.IsBadHabit || item.InheritParentBadHabit && !underExistingParent && HabitSemantics.TakesBadHabitMark(parent, item.Title);

    private static Result<Habit> CatchUp(Habit habit, DateOnly today, int weekStartDay)
    {
        var caughtUp = HabitScheduleService.CatchUpToToday(habit, today, weekStartDay);
        return caughtUp.IsFailure ? caughtUp.PropagateError<Habit>() : Result.Success(habit);
    }

    /// <summary>A top-level habit of a single create lands on the first of its weekdays. Any other habit starts on its own date, or with its parent.</summary>
    private static DateOnly InitialDueDate(bool singleCreate, Habit? parent, DateOnly today,
        (DateOnly? StartDate, DateOnly? DueDate) stored, IReadOnlyList<DayOfWeek>? days, bool underExistingParent) =>
        singleCreate
            ? HabitScheduleService.InitialDueDate(today, stored.DueDate, stored.StartDate, days)
            : stored.StartDate ?? stored.DueDate ?? FallbackDueDate(parent, today, underExistingParent);

    private static DateOnly FallbackDueDate(Habit? parent, DateOnly today, bool underExistingParent) =>
        parent is null ? today
            : underExistingParent && parent.NextDueDate < today ? today : parent.NextDueDate;

    private static IReadOnlyList<int>? ResolveMonthDays(BulkHabitItem item, Habit? parent, bool inheritsCadence) =>
        item.MonthDays ?? (inheritsCadence && parent?.MonthDays is { Count: > 0 } inherited ? inherited : null);

    private static bool HasExplicitCadence(BulkHabitItem item) =>
        item.FrequencyUnit is not null || item.FrequencyQuantity is not null
        || item.IntervalWeeks is not null || item.Days is not null || item.MonthDays is not null;

    private static string? DetermineField(string? code, string error)
    {
        if (code == DomainErrors.FrequencyQuantityInvalid.Code)
            return nameof(BulkHabitItem.FrequencyQuantity);
        if (code == DomainErrors.IntervalWeeksInvalid.Code)
            return nameof(BulkHabitItem.IntervalWeeks);
        if (code == DomainErrors.MonthDaysInvalid.Code || code == DomainErrors.MonthDaysRequireMonth.Code)
            return nameof(BulkHabitItem.MonthDays);
        if (code == DomainErrors.EndDateBeforeStartDate.Code || code == DomainErrors.OneTimeTaskHasEndDate.Code)
            return nameof(BulkHabitItem.EndDate);
        if (code == DomainErrors.EndTimeBeforeStartTime.Code)
            return nameof(BulkHabitItem.DueEndTime);
        if (code == DomainErrors.BadHabitNegatedName.Code)
            return nameof(BulkHabitItem.IsBadHabit);
        if (error.Contains("title", StringComparison.OrdinalIgnoreCase))
            return "Title";
        if (error.Contains("frequency", StringComparison.OrdinalIgnoreCase))
            return "FrequencyUnit";
        if (error.Contains("days", StringComparison.OrdinalIgnoreCase))
            return "Days";
        return null;
    }
}
