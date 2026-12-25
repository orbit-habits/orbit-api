using Orbit.Application.Chat;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Loop;

/// <summary>A small account on Wednesday 2026-10-14, for the tests of the loop.</summary>
internal static class LoopAccount
{
    public static readonly DateOnly Today = new(2026, 10, 14);
    public static readonly Guid Person = Guid.Parse("7f0d2c64-0a3b-4a53-9b0e-3a6f0a7d1c55");
    private static readonly DateTime Created = new(2026, 8, 3, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A habit that started in the past. The domain moves its due date to <paramref name="due"/>, as earlier records do.</summary>
    public static Habit Daily(string title, DateOnly? due = null, DateOnly? start = null, DateTime? created = null, bool bad = false,
        TimeOnly? time = null, IReadOnlyList<DayOfWeek>? days = null, DateOnly? end = null)
    {
        var (first, next) = (start ?? new DateOnly(2026, 8, 3), due ?? Today);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Person, title, FrequencyUnit.Day, 1, first, IsBadHabit: bad,
            DueTime: time, Days: days, EndDate: end, CreatedAtUtc: created ?? Created, StartDate: first)).Value;
        if (habit.NextDueDate < next) habit.AdvanceDueDate(next.AddDays(-1), 1);
        return habit;
    }

    public static Habit Task(string title, DateOnly due, TimeOnly? time = null, DateTime? created = null) => Habit.Create(new HabitCreateParams(
        HabitSchedule.OneTime, Person, title, null, null, due, DueTime: time, CreatedAtUtc: created ?? Created)).Value;

    public static Habit Someday(string title) => Habit.Create(new HabitCreateParams(
        HabitSchedule.General, Person, title, null, null, Today, CreatedAtUtc: Created)).Value;

    public static Habit Flexible(string title, int times) => Habit.Create(new HabitCreateParams(
        HabitSchedule.Flexible, Person, title, FrequencyUnit.Week, times, new DateOnly(2026, 8, 3), CreatedAtUtc: Created)).Value;

    public static Habit DoneOn(this Habit habit, params DateOnly[] dates)
    {
        foreach (var date in dates)
            if (habit.Log(date, advanceDueDate: false).IsFailure) throw new InvalidOperationException($"No record on {date}.");
        return habit;
    }

    public static AccountRecords Of(IReadOnlyList<Habit> habits, IReadOnlyList<Goal>? goals = null, IReadOnlyList<Tag>? tags = null,
        IEnumerable<Habit>? overdue = null, IEnumerable<Habit>? today = null, IEnumerable<Habit>? done = null, IEnumerable<Habit>? skipped = null) =>
        new(User.Create("Ana", "ana@example.com").Value, habits, goals ?? [], tags ?? [],
            new HabitTodaySnapshot(Ids(today), Ids(overdue), Ids(done)) { SkippedIds = Ids(skipped) },
            Today, Today.ToDateTime(new TimeOnly(9, 30)), TimeZoneInfo.Utc, "en");

    private static HashSet<Guid> Ids(IEnumerable<Habit>? habits) => [.. (habits ?? []).Select(habit => habit.Id)];
}
