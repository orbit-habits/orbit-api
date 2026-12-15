using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Habits.Services;

public static class SiblingTitleDisambiguator
{
    /// <summary>
    /// Maps each habit that shares its exact title with another sibling to a positional suffix
    /// (" (1 of 3)"), so identical repeated habits render as distinct, countable lines a language
    /// model cannot silently collapse into one. Habits whose title is unique among the siblings are
    /// absent from the result. Input order defines the numbering.
    /// </summary>
    public static IReadOnlyDictionary<Guid, string> ComputeSuffixes(IReadOnlyList<Habit> orderedSiblings) => Groups(orderedSiblings)
        .SelectMany(group => group.Select((habit, index) => (habit.Id, Suffix: $" ({index + 1} of {group.Length})")))
        .ToDictionary(entry => entry.Id, entry => entry.Suffix);

    /// <summary>
    /// The same-title groups of the habit index. The n of a habit's (n of N) label is its place in its group plus one, and
    /// N is the size of the group: the habits that the index prints under one parent, by exact title, in the app list order.
    /// </summary>
    public static IReadOnlyList<Habit[]> IndexGroups(IEnumerable<Habit> habits, Func<Habit, bool> isDoneToday)
    {
        var children = habits.ToLookup(habit => habit.ParentHabitId);
        var groups = new List<Habit[]>();
        var pending = new Stack<Guid?>([null]);
        while (pending.TryPop(out var parentId))
        {
            var level = IndexLevel(children, parentId, isDoneToday);
            groups.AddRange(Groups(level));
            level.ToList().ForEach(habit => pending.Push(habit.Id));
        }
        return groups;
    }

    /// <summary>The habits that the habit index prints under <paramref name="parentId"/>, in the app list order.</summary>
    public static IReadOnlyList<Habit> IndexLevel(ILookup<Guid?, Habit> children, Guid? parentId, Func<Habit, bool> isDoneToday) =>
        [.. HabitAppListOrder.Level(children[parentId].Where(habit => IsIndexed(habit, children, isDoneToday)))];

    private static bool IsIndexed(Habit habit, ILookup<Guid?, Habit> children, Func<Habit, bool> isDoneToday) =>
        !habit.IsCompleted
        || (habit.Schedule is HabitSchedule.OneTime or HabitSchedule.General) && isDoneToday(habit)
        || children[habit.Id].Any(child => IsIndexed(child, children, isDoneToday));

    private static IEnumerable<Habit[]> Groups(IReadOnlyList<Habit> orderedSiblings) => orderedSiblings
        .GroupBy(habit => habit.Title, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.ToArray());
}
