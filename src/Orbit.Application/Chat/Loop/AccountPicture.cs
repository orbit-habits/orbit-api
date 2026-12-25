using System.Globalization;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Chat.Loop;

/// <summary>What the account holds at the start of a message. Each habit has its records of <see cref="AccountPicture.Days"/> days.</summary>
internal sealed record AccountRecords(User? User, IReadOnlyList<Habit> Habits, IReadOnlyList<Goal> Goals, IReadOnlyList<Tag> Tags,
    HabitTodaySnapshot Day, DateOnly Today, DateTime NowLocal, TimeZoneInfo Zone, string Language);

/// <summary>
/// Writes the account in short lines. The person already sees these facts in the app, so the model starts with them and
/// does not need a tool to know which item a request means. Counts come from here and not from the head of the model.
/// </summary>
internal static class AccountPicture
{
    public const int Days = 28;
    private const int NextDays = 21;
    private const int DoneDays = 7;
    private const int MostDone = 80;
    private const int FarthestNextDay = 366;
    private const int NearDays = 180;
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    /// <summary>What is true only at this minute. It goes after the conversation, so the account text above it stays the same.</summary>
    public static string Now(AccountRecords account) => "# Now\n"
        + string.Create(Text, $"It is {account.NowLocal.ToString("dddd yyyy-MM-dd HH:mm", Text)}.")
        + (account.User is { } user ? string.Create(Text, $" The streak is {user.CurrentStreak} days now, {user.LongestStreak} at most.") : string.Empty);

    public static IReadOnlyList<AccountSection> Read(AccountRecords account, ShortIds ids)
    {
        account = InFixedOrder(account);
        var from = account.Today.AddDays(-Days);
        var weekStart = account.User?.WeekStartDay ?? 1;
        var records = HabitRecords.Read(account.Habits, from, account.Today.AddDays(-1), account.Zone, weekStart).ToLookup(day => day.Habit.Id);
        var shown = account.Habits.Where(habit => !habit.IsCompleted
            || habit.Logs.Any(log => !log.IsDeleted && log.Value > 0 && log.Date > account.Today.AddDays(-DoneDays))).ToArray();
        var children = shown.ToLookup(habit => habit.ParentHabitId);
        var items = HabitAppListOrder.Level(shown.Where(habit => habit.ParentHabitId is null || shown.All(other => other.Id != habit.ParentHabitId)))
            .Select(habit => string.Join('\n', Tree(habit, children, 0, account, records, ids))).ToList();
        if (shown.Length == 0) items.Add("No item yet.");
        var finished = account.Habits.Except(shown).Select(habit => (Habit: habit, Date: habit.Logs.Where(log => !log.IsDeleted && log.Value > 0).Select(log => (DateOnly?)log.Date).Max()))
            .Where(item => item.Date is not null).OrderByDescending(item => item.Date).ToArray();
        if (finished.Length > 0)
            items.Add($"Done before {Date(account.Today.AddDays(1 - DoneDays))}, and still in the account: "
                + string.Join(", ", finished.Take(MostDone).Select(item => $"[{ids.Of(item.Habit.Id)}] {Line(item.Habit.Title, 60)} ({item.Date!.Value.ToString("MM-dd", Text)})")));
        if (account.Habits.Count - shown.Length > Math.Min(finished.Length, MostDone))
            items.Add($"Not listed: {account.Habits.Count - shown.Length - Math.Min(finished.Length, MostDone)} older completed items. query_habits with is_completed true finds them.");
        var all = shown.Where(habit => !habit.IsBadHabit && habit.Schedule == HabitSchedule.Recurring).SelectMany(habit => records[habit.Id]).Where(day => day.Planned).ToArray();
        if (all.Length > 0)
            items.Add($"All repeating habits together, sub-habits included and one-time tasks left out: {HabitRecords.Count(all)}; {Weekdays(all, weekStart)}; {Weeks(all, account.Today, weekStart)}.{Loose(shown, records, all)}");
        return
        [
            new($"# The account on {Date(account.Today)}", [$"Time zone: {account.User?.TimeZone ?? "UTC"}. Language of the app: {account.Language}.", Person(account)]),
            new("## Calendar", Calendar(account.Today, weekStart)),
            new($"## Items, in the order of the app. An indented line is a sub-habit. An emoji before a name is the icon of the item and no part of its name. A date with no year is the one nearest to today. A line names everything that its item has: with no reminder, note or tag in the line, the item has none. The record of an item is its own, so the record of an item with sub-habits does not say that they were done. The counts cover the {Days} whole days from {Date(from)} to yesterday, as done/planned. The counts of the weeks start with the week of {Date(HabitRecords.WeekStart(from, weekStart))}. Today is not over, so it is only in the state of the item.", items),
            new("## Goals", account.Goals.Count == 0 ? ["No goal yet."] : [.. account.Goals.Select(goal => Goal(goal, account.Today, account.Zone, ids))]),
            new("## Tags", ["Tags: " + (account.Tags.Count == 0 ? "none" : string.Join(", ", account.Tags.Select(tag => $"[{ids.Of(tag.Id)}] {Line(tag.Name, 60)}")))]),
            new($"## The next {NextDays} days", Ahead(shown, account.Today, weekStart, account.Day.OverdueIds))
        ];
    }

    /// <summary>The database gives rows in any order. The same account must give the same text, or the provider bills all of it again.</summary>
    private static AccountRecords InFixedOrder(AccountRecords account) => account with
    {
        Habits = [.. account.Habits.OrderBy(habit => habit.CreatedAtUtc).ThenBy(habit => habit.Id)],
        Goals = [.. account.Goals.OrderBy(goal => goal.Position).ThenBy(goal => goal.CreatedAtUtc).ThenBy(goal => goal.Id)],
        Tags = [.. account.Tags.OrderBy(tag => tag.Name, StringComparer.Ordinal)]
    };

    /// <summary>One line of text of the person: no line break, no separator and no control character, so it cannot look like a new line of the account.</summary>
    public static string Line(string? text, int most)
    {
        var line = string.Join(' ', new string((text ?? string.Empty).Select(letter => char.IsControl(letter) || char.IsSeparator(letter) ? ' ' : letter).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= most ? line : line[..(char.IsHighSurrogate(line[most - 1]) ? most - 1 : most)] + "...";
    }

    public static string Date(DateOnly date) => date.ToString("ddd yyyy-MM-dd", Text);

    /// <summary>A date near today has no year: the title of the account text names the year, and most lines have a date.</summary>
    private static string Near(DateOnly date, DateOnly today) => Math.Abs(date.DayNumber - today.DayNumber) <= NearDays ? ShortDate(date) : Date(date);

    private static string ShortDate(DateOnly date) => date.ToString("ddd MM-dd", Text);

    public static string Schedule(Habit habit, DateOnly today)
    {
        var quantity = habit.FrequencyQuantity ?? 1;
        var until = habit.EndDate is { } end ? $" until {Near(end, today)}" : string.Empty;
        if (habit.Schedule == HabitSchedule.General) return "task with no date";
        if (habit.Schedule == HabitSchedule.OneTime || habit.FrequencyUnit is null) return habit.NextDueDate == today ? "task for today" : "task on " + Near(habit.NextDueDate, today);
        if (habit.Schedule == HabitSchedule.Flexible)
            return $"{quantity} times a {habit.FrequencyUnit.ToString()!.ToLowerInvariant()} on any day{until}";
        var every = habit.FrequencyUnit switch
        {
            FrequencyUnit.Day when habit.Days.Count > 0 => string.Join(' ', habit.Days.OrderBy(day => ((int)day + 6) % 7).Select(day => day.ToString()[..3])),
            FrequencyUnit.Day => quantity == 1 ? "every day" : $"every {quantity} days",
            FrequencyUnit.Week => (quantity == 1 ? "every week" : $"every {quantity} weeks") + " on " + habit.NextDueDate.DayOfWeek.ToString()[..3],
            FrequencyUnit.Month => (quantity == 1 ? "every month" : $"every {quantity} months") + " on day "
                + (habit.MonthDays.Count > 0 ? string.Join(" and ", habit.MonthDays) : (habit.OriginalDayOfMonth ?? habit.NextDueDate.Day).ToString(Text)),
            _ => (quantity == 1 ? "every year" : $"every {quantity} years") + " on " + habit.NextDueDate.ToString("MM-dd", Text)
        };
        return every + (habit.IntervalWeeks is > 1 ? $", every {habit.IntervalWeeks} weeks" : string.Empty) + until;
    }

    /// <summary>The records that the planned days do not hold, so that a total of the work of the person leaves nothing out.</summary>
    private static string Loose(Habit[] shown, ILookup<Guid, HabitDay> records, HabitDay[] planned)
    {
        var loose = shown.Where(habit => !habit.IsBadHabit && habit.Schedule is HabitSchedule.Recurring or HabitSchedule.Flexible)
            .Sum(habit => records[habit.Id].Count(day => day.Done && !day.Planned));
        return loose == 0 ? string.Empty
            : $" With {loose} more records of flexible habits and of days with no plan, the person did {planned.Count(day => day.Done) + loose} in all.";
    }

    private static string Person(AccountRecords account)
    {
        var user = account.User;
        if (user is null) return "No profile.";
        var clock = user.Uses24HourClockPreference is false ? "12-hour clock" : "24-hour clock";
        return $"Person: {Line(user.Name, 80)}. Plan: {(user.HasProAccess ? "Pro" : "Free")}. {clock}. The week starts on {(DayOfWeek)user.WeekStartDay}.";
    }

    private static string[] Calendar(DateOnly today, int weekStart)
    {
        var first = HabitRecords.WeekStart(today, weekStart);
        string[] names = ["two weeks ago", "last week", "this week", "next week", "in two weeks", "in three weeks"];
        return [.. names.Select((name, index) => $"{name}: "
            + string.Join(", ", Enumerable.Range(0, 7).Select(day => first.AddDays(7 * (index - 2) + day))
                .Select((date, day) => (day == 0 || date.Year != date.AddDays(-1).Year ? Date(date) : ShortDate(date)) + (date == today ? $" (today, {6 - day} days of this week left after it)" : string.Empty))))];
    }

    private static IEnumerable<string> Tree(Habit habit, ILookup<Guid?, Habit> children, int depth, AccountRecords account,
        ILookup<Guid, HabitDay> records, ShortIds ids) => HabitAppListOrder.Level(children[habit.Id])
        .SelectMany(child => Tree(child, children, depth + 1, account, records, ids))
        .Prepend(new string(' ', depth * 2) + Item(habit, account, [.. records[habit.Id]], ids));

    private static string Item(Habit habit, AccountRecords account, HabitDay[] days, ShortIds ids)
    {
        var parts = new List<string> { $"[{ids.Of(habit.Id)}] {(habit.Emoji is { Length: > 0 } ? habit.Emoji + " " : string.Empty)}{Line(habit.Title, 200)}" };
        parts.Add((habit.IsBadHabit ? "bad habit, " : string.Empty) + Schedule(habit, account.Today) + Time(habit));
        if (State(habit, account) is { } state) parts.Add(state);
        if (Reminder(habit) is { } reminder) parts.Add(reminder);
        if (habit.Tags.Count > 0) parts.Add("tags " + string.Join(", ", habit.Tags.OrderBy(tag => tag.Name, StringComparer.Ordinal).Select(tag => Line(tag.Name, 60))));
        if (!string.IsNullOrWhiteSpace(habit.Description)) parts.Add("note: " + Line(habit.Description, 200));
        if (habit.ChecklistItems.Count > 0)
            parts.Add("checklist: " + string.Join("; ", habit.ChecklistItems.Take(30).Select(item => (item.IsChecked ? "[x] " : "[ ] ") + Line(item.Text, 100))));
        if (habit.Schedule is HabitSchedule.Recurring or HabitSchedule.Flexible) parts.Add(Record(habit, account, days));
        return string.Join(" | ", parts);
    }

    private static string Time(Habit habit) => habit.DueTime is { } start
        ? " at " + start.ToString("HH:mm", Text) + (habit.DueEndTime is { } end ? " to " + end.ToString("HH:mm", Text) : string.Empty)
        : habit.DueEndTime is { } deadline ? " until " + deadline.ToString("HH:mm", Text) : string.Empty;

    private static string? State(Habit habit, AccountRecords account)
    {
        if (habit.IsCompleted) return habit.Logs.Where(log => !log.IsDeleted && log.Value > 0).Select(log => (DateOnly?)log.Date).Max() is { } done
            ? done == account.Today ? "done today" : "done on " + Near(done, account.Today) : "done";
        if (account.Day.DoneTodayIds.Contains(habit.Id)) return habit.IsBadHabit ? "slip today" : "done today";
        if (account.Day.SkippedIds.Contains(habit.Id)) return "skipped today";
        if (account.Day.OverdueIds.Contains(habit.Id)) return habit.Schedule == HabitSchedule.OneTime ? "overdue" : $"missed since {OpenDay(habit, account)}{Next(habit, account)}";
        if (account.Day.TodayIds.Contains(habit.Id) && !habit.IsBadHabit) return habit.Schedule == HabitSchedule.OneTime && habit.NextDueDate == account.Today ? null : "to do today";
        return habit.Schedule == HabitSchedule.Recurring && !habit.IsBadHabit ? "next on " + OpenDay(habit, account) : null;
    }

    private static string OpenDay(Habit habit, AccountRecords account) => Near(HabitScheduleService.DisplayDueDate(habit), account.Today);

    /// <summary>The next planned day of a habit with a missed day, so the missed day does not read as a thing to do now.</summary>
    private static string? Next(Habit habit, AccountRecords account)
    {
        for (var ahead = 0; ahead <= FarthestNextDay; ahead++)
        {
            if (HabitScheduleService.IsHabitDueOnDate(habit, account.Today.AddDays(ahead), account.User?.WeekStartDay ?? 1))
                return ahead == 0 ? ", to do today" : ", next on " + Near(account.Today.AddDays(ahead), account.Today);
        }
        return null;
    }

    private static string? Reminder(Habit habit)
    {
        if (habit.RepeatIntervalMinutes is { } minutes) return $"reminder each {minutes} minutes";
        if (!habit.ReminderEnabled) return null;
        var times = habit.RelativeReminders.Select(reminder => reminder.MinutesBefore is { } before ? $"{before} min before" : $"{When(reminder.When)} {reminder.Time?.ToString("HH:mm", Text)}")
            .Concat(habit.ScheduledReminders.Select(reminder => $"{When(reminder.When)} {reminder.Time.ToString("HH:mm", Text)}")).ToArray();
        if (times.Length == 0 && habit.DueTime is not null) times = [.. habit.ReminderTimes.Select(before => $"{before} min before")];
        return times.Length == 0 ? null : "reminder " + string.Join(", ", times);
    }

    private static string When(ScheduledReminderWhen? when) => when == ScheduledReminderWhen.DayBefore ? "the day before at" : "the same day at";

    private static string Record(Habit habit, AccountRecords account, HabitDay[] days)
    {
        var weekStart = account.User?.WeekStartDay ?? 1;
        var createdOn = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(habit.CreatedAtUtc, DateTimeKind.Utc), account.Zone));
        var made = createdOn > account.Today.AddDays(-Days) ? $"made on {ShortDate(createdOn)}, " : string.Empty;
        var plan = HabitRecords.Plan(habit, days, account.Today.AddDays(-Days), account.Today.AddDays(-1), account.Zone, weekStart);
        if (days.Length == 0) return made + (habit.IsBadHabit ? "0 slips" : plan.Asked > 0 ? HabitRecords.Count(days, plan) + ", never done" : "no record");
        if (habit.IsBadHabit) return $"{made}{days.Length} days with a slip: {Weekdays(days, weekStart)}; {Weeks(days, account.Today, weekStart)}";
        var last = days.LastOrDefault(day => day.Done) is { } done ? "last done " + ShortDate(done.Date) : "never done";
        return $"{made}{HabitRecords.Count(days, plan)}: {Weekdays(days, weekStart)}; {Weeks(days, account.Today, weekStart)}; {last}";
    }

    private static string Weekdays(HabitDay[] days, int weekStart)
    {
        var groups = days.GroupBy(day => day.Date.DayOfWeek).OrderBy(group => ((int)group.Key - weekStart + 7) % 7).ToArray();
        int[] planned = [.. groups.Select(group => group.Count(day => day.Planned)).Distinct()];
        return planned is [> 0] && groups.Length > 1
            ? string.Join(' ', groups.Select(group => $"{group.Key.ToString()[..3]} {group.Count(day => day.Planned && day.Done)}")) + $" of {planned[0]} each"
            : string.Join(' ', groups.Select(group => $"{group.Key.ToString()[..3]} {Short(group)}"));
    }

    private static string Weeks(HabitDay[] days, DateOnly today, int weekStart)
    {
        var first = HabitRecords.WeekStart(today.AddDays(-Days), weekStart);
        var weeks = days.ToLookup(day => HabitRecords.WeekStart(day.Date, weekStart));
        return "weeks " + string.Join(' ', Enumerable.Range(0, (HabitRecords.WeekStart(today, weekStart).DayNumber - first.DayNumber) / 7 + 1)
            .Select(index => Short(weeks[first.AddDays(7 * index)])));
    }

    private static string Short(IEnumerable<HabitDay> days)
    {
        var all = days as IReadOnlyCollection<HabitDay> ?? days.ToArray();
        var planned = all.Count(day => day.Planned);
        return planned == 0 ? all.Count(day => day.Done).ToString(Text) : $"{all.Count(day => day.Planned && day.Done)}/{planned}";
    }

    private static string Dated(IEnumerable<Habit> habits) =>
        string.Join(", ", habits.Select(habit => $"{Line(habit.Title, 60)} ({HabitScheduleService.DisplayDueDate(habit).ToString("MM-dd", Text)})"));

    private static List<string> Ahead(Habit[] habits, DateOnly today, int weekStart, IReadOnlySet<Guid> overdue)
    {
        var lines = new List<string>();
        var late = habits.Where(habit => !habit.IsCompleted && habit.Schedule == HabitSchedule.OneTime && habit.NextDueDate < today).OrderBy(habit => habit.NextDueDate).ToArray();
        if (late.Length > 0) lines.Add($"overdue tasks: {late.Length}: " + Dated(late));
        var missed = habits.Where(habit => habit.Schedule == HabitSchedule.Recurring && overdue.Contains(habit.Id)).OrderBy(habit => HabitScheduleService.DisplayDueDate(habit)).ToArray();
        if (missed.Length > 0) lines.Add($"repeating habits with a missed day: {missed.Length}: " + Dated(missed));
        var days = Enumerable.Range(0, NextDays).Select(index => today.AddDays(index)).Select(date => (Date: date, Due: habits.Where(habit =>
            !habit.IsCompleted && !habit.IsBadHabit && habit.Schedule is HabitSchedule.OneTime or HabitSchedule.Recurring
            && HabitScheduleService.IsHabitDueOnDate(habit, date, weekStart)).ToArray())).ToArray();
        // WHY: an item of every day has one line and the counts share one line, so a new habit changes few lines and not one for each day. https://developers.openai.com/api/docs/guides/prompt-caching
        var always = days.Select(day => day.Due.AsEnumerable()).Aggregate((all, due) => all.Intersect(due)).Where(HasTime).ToArray();
        if (always.Length > 0) lines.Add("each of these days has: " + Timed(always));
        // WHY: days that hold the same habits share one line, so a working week does not repeat its words. https://developers.openai.com/api/docs/guides/prompt-caching
        foreach (var same in days.Select(day => (day.Date, Habits: Timed(day.Due.Except(always).Where(habit => HasTime(habit) && habit.Schedule == HabitSchedule.Recurring))))
            .Where(day => day.Habits.Length > 0).GroupBy(day => day.Habits, StringComparer.Ordinal))
            lines.Add($"{string.Join(", ", same.Select(day => ShortDate(day.Date)))} repeat: {same.Key}");
        foreach (var (date, due) in days)
        {
            var timed = due.Where(habit => habit.Schedule == HabitSchedule.OneTime && HasTime(habit)).ToArray();
            var tasks = due.Where(habit => habit.Schedule == HabitSchedule.OneTime && !HasTime(habit)).Select(habit => Line(habit.Title, 60)).ToArray();
            if (timed.Length > 0) lines.Add($"{ShortDate(date)} tasks with a time: {Timed(timed)}");
            if (tasks.Length > 0) lines.Add($"{ShortDate(date)} tasks with no time: {tasks.Length}: {string.Join(", ", tasks)}");
        }
        lines.AddRange(days.Chunk(7).Select(week =>
            $"number of items on each day from {ShortDate(week[0].Date)}, the habits with no time included: " + string.Join(", ", week.Select(day => $"{day.Date.DayOfWeek.ToString()[..3]} {day.Due.Length}"))));
        return lines;
    }

    private static bool HasTime(Habit habit) => habit.DueTime is not null || habit.DueEndTime is not null;

    private static string Timed(IEnumerable<Habit> habits) => string.Join(", ", habits.OrderBy(habit => habit.DueTime ?? habit.DueEndTime)
        .Select(habit => $"{Time(habit).Replace(" at ", string.Empty, StringComparison.Ordinal).Replace(" to ", "-", StringComparison.Ordinal).Trim()} {Line(habit.Title, 60)}"));

    private static string Goal(Goal goal, DateOnly today, TimeZoneInfo zone, ShortIds ids)
    {
        var progress = goal.TargetValue == 0 ? string.Empty : $" ({Math.Round(100 * goal.CurrentValue / goal.TargetValue)}%)";
        return $"[{ids.Of(goal.Id)}] {Line(goal.Title, 200)} | {goal.CurrentValue.ToString("0.##", Text)} of {goal.TargetValue.ToString("0.##", Text)} {Line(goal.Unit, 40)}{progress}"
            + (goal.Type == GoalType.Streak ? " | streak goal" : string.Empty)
            + (goal.Deadline is { } deadline ? " | deadline " + Near(deadline, today) : " | no deadline")
            + Pace(goal, today, zone)
            + (goal.Status == GoalStatus.Active ? string.Empty : " | " + goal.Status)
            + (string.IsNullOrWhiteSpace(goal.Description) ? string.Empty : " | note: " + Line(goal.Description, 200))
            + " | started " + Started(goal, zone).ToString("yyyy-MM-dd", Text)
            + (goal.Habits.Count == 0 ? string.Empty : " | habits " + string.Join(", ", goal.Habits.OrderBy(habit => habit.CreatedAtUtc).ThenBy(habit => habit.Id).Select(habit => $"[{ids.Of(habit.Id)}] {Line(habit.Title, 60)}")));
    }

    /// <summary>What an open goal needs until its deadline and what it had until now, so a verdict stands on two numbers.</summary>
    private static string Pace(Goal goal, DateOnly today, TimeZoneInfo zone)
    {
        var missing = goal.TargetValue - goal.CurrentValue;
        if (goal.Status != GoalStatus.Active || goal.Type == GoalType.Streak || missing <= 0 || goal.Deadline is not { } deadline) return string.Empty;
        var left = deadline.DayNumber - today.DayNumber;
        var passed = Math.Max(1, today.DayNumber - Started(goal, zone).DayNumber);
        var needs = left > 0 ? $"{left} days left, needs {AWeek(missing, left)} a week" : left == 0 ? "the deadline is today" : "the deadline is over";
        return $" | {missing.ToString("0.##", Text)} missing, {needs}, had {AWeek(goal.CurrentValue, passed)} a week in its {passed} days if it started at 0";
    }

    private static DateOnly Started(Goal goal, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(goal.CreatedAtUtc, DateTimeKind.Utc), zone));

    private static string AWeek(decimal amount, int days) => (amount * 7 / days).ToString("0.##", Text);
}
