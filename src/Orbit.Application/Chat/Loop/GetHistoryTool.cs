using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Loop;

public sealed record HistoryRead(string Period, string Counts, string Total, IReadOnlyList<string> Rows, string? More);

/// <summary>Counts what was planned and what was done in a period, grouped the way that the question needs.</summary>
public sealed class GetHistoryTool(IGenericRepository<Habit> habits, IGenericRepository<User> users, IUserDateService dates) : IAiTool
{
    public const string ToolName = "get_history";
    private const int MostDays = 400;
    private const int MostRows = 400;
    private static readonly string[] Groups = ["habit", "weekday", "day", "week", "month", "tag", "hour"];
    private static readonly CultureInfo Text = CultureInfo.InvariantCulture;

    public string Name => ToolName;
    public bool IsReadOnly => true;
    public string Description => "Count what was done and what was planned in a period, grouped by habit, weekday, day, week, month, tag or hour.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            from = new { type = JsonSchemaTypes.String, description = "YYYY-MM-DD" },
            to = new { type = JsonSchemaTypes.String, description = "YYYY-MM-DD" },
            group_by = new { type = JsonSchemaTypes.Array, items = new { type = JsonSchemaTypes.String, @enum = Groups }, description = "One or two groups" },
            habit_ids = new { type = JsonSchemaTypes.Array, items = new { type = JsonSchemaTypes.String } },
            tag = new { type = JsonSchemaTypes.String },
            bad_habits = new { type = JsonSchemaTypes.Boolean, description = "true counts the slips of bad habits" }
        },
        required = new[] { "from", "to", "group_by" }
    };

    public async Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        if (JsonArgumentParser.ParseDateOnly(args, "from") is not { } from || JsonArgumentParser.ParseDateOnly(args, "to") is not { } to || to < from)
            return new(false, Error: "from and to must be dates as YYYY-MM-DD, with from before to.");
        if (to.DayNumber - from.DayNumber > MostDays) return new(false, Error: $"One call covers at most {MostDays} days. Use a shorter period or two calls.");
        var groups = JsonArgumentParser.ParseStringArray(args, "group_by") ?? [];
        if (groups.Count is 0 or > 2 || groups.Any(group => !Groups.Contains(group)))
            return new(false, Error: $"group_by holds one or two of: {string.Join(", ", Groups)}.");
        var asked = JsonArgumentParser.ParseStringArray(args, "habit_ids") ?? [];
        var ids = asked.Select(id => Guid.TryParse(id, out var parsed) ? parsed : Guid.Empty).ToHashSet();
        var slips = JsonArgumentParser.GetOptionalBool(args, "bad_habits") == true;
        if (await users.GetByIdAsync(userId, ct) is not { } user) return ToolResult.FromFailure(Domain.Common.Result.Failure(ErrorMessages.UserNotFound));
        var rows = await habits.FindAsync(habit => habit.UserId == userId && !habit.IsDeleted && (ids.Count == 0 ? habit.IsBadHabit == slips : ids.Contains(habit.Id)),
            query => query.Include(habit => habit.Tags).Include(habit => habit.Logs.Where(log => !log.IsDeleted && log.Date >= from && log.Date <= to)).AsSplitQuery(), ct);
        if (ids.Count > 0 && rows.Count < ids.Count) return new(false, Error: "One of the habit_ids is not an item of this account.");
        var tag = JsonArgumentParser.GetOptionalString(args, "tag");
        var chosen = rows.Where(habit => string.IsNullOrWhiteSpace(tag) || habit.Tags.Any(item => HabitNameMatcher.Matches(item.Name, tag))).ToArray();
        var zone = TimeZoneHelper.FindTimeZone(user.TimeZone);
        var today = await dates.GetUserTodayAsync(userId, ct);
        var ahead = from > today;
        var last = LastPlannedDay(from, to, today);
        var days = HabitRecords.Read(chosen, from, to, zone, user.WeekStartDay).Where(day => day.Date <= last || day.Done).ToArray();
        var grouped = days.SelectMany(day => Keys(day, groups[0], user.WeekStartDay, zone).SelectMany(first =>
                groups.Count == 1 ? [(Keys: new[] { first }, Day: day)] : Keys(day, groups[1], user.WeekStartDay, zone).Select(second => (Keys: new[] { first, second }, Day: day))))
            .GroupBy(item => string.Join(" | ", item.Keys.Select(key => key.Label)))
            .OrderBy(group => group.First().Keys[0].Order, StringComparer.Ordinal).ThenBy(group => group.First().Keys[^1].Order, StringComparer.Ordinal).ToArray();
        var recorded = days.ToLookup(day => day.Habit);
        var plans = chosen.ToDictionary(habit => habit, habit => HabitRecords.Plan(habit, recorded[habit], from, last, zone, user.WeekStartDay));
        var lines = grouped.Take(MostRows).Select(group => Row(group.Key, [.. group.Select(item => item.Day)], plans, groups, ahead)).Concat(NeverDone(days, plans, groups, ahead)).ToArray();
        return new(true, Payload: new HistoryRead($"{AccountPicture.Date(from)} to {AccountPicture.Date(to)}",
            Meaning(chosen, from, to, today),
            Total(chosen, days, plans, ahead), lines,
            grouped.Length > MostRows ? $"{grouped.Length - MostRows} more rows. Ask for a shorter period or a wider group." : null));
    }

    private static string HabitLabel(Habit habit) => $"[{habit.Id}] {AccountPicture.Line(habit.Title, 120)}";

    /// <summary>A day after today is no miss yet, so the plan ends today. A period that did not start shows its whole plan.</summary>
    private static DateOnly LastPlannedDay(DateOnly from, DateOnly to, DateOnly today) => from > today || to < today ? to : today;

    private static string Meaning(Habit[] chosen, DateOnly from, DateOnly to, DateOnly today) => chosen.Length > 0 && chosen.All(habit => habit.IsBadHabit)
        ? "slips. A bad habit has no plan, so a day, a week or a month that has no row has 0 slips."
        : "done of planned on the planned days. A habit of some times a week, with no named day, has its plan only in the group habit. A count with no plan is a number of records." + Open(from, to, today);

    private static string Open(DateOnly from, DateOnly to, DateOnly today) => from > today ? " The period did not start, so nothing in it is a miss."
        : to < today ? string.Empty
        : " Today is not over, so an open item of today is no miss." + (to > today ? " The plan of the days after today is not in the count." : string.Empty);

    private static string Count(IReadOnlyCollection<HabitDay> days, FlexiblePlan plan, bool ahead)
    {
        var planned = plan.Asked > 0 ? plan.Asked : days.Count(day => day.Planned);
        return ahead && planned > 0 && !days.Any(day => day.Done) ? $"{planned.ToString(Text)} planned" : HabitRecords.Count(days, plan);
    }

    private static string Total(Habit[] chosen, HabitDay[] days, Dictionary<Habit, FlexiblePlan> plans, bool ahead)
    {
        var plan = chosen.All(habit => habit.Schedule == HabitSchedule.Flexible) ? new FlexiblePlan(plans.Values.Sum(item => item.Asked), plans.Values.Sum(item => item.Kept)) : default;
        if (days.Length > 0 || plan.Asked > 0) return Count(days, plan, ahead);
        return chosen.Length > 0 && chosen.All(habit => habit.IsBadHabit) ? "0" : "no plan and no record in this period";
    }

    private static bool OnlyByHabit(IReadOnlyList<string> groups) => groups is ["habit"];

    private static string Row(string label, HabitDay[] days, Dictionary<Habit, FlexiblePlan> plans, IReadOnlyList<string> groups, bool ahead) =>
        $"{label}: {(groups.Contains("hour") ? days.Length.ToString(Text) : Count(days, OnlyByHabit(groups) ? plans[days[0].Habit] : default, ahead))}{Notes(days)}";

    /// <summary>A habit of some times a week has no planned day, so with no record it has no row. Its plan still says that it was missed.</summary>
    private static IEnumerable<string> NeverDone(HabitDay[] days, Dictionary<Habit, FlexiblePlan> plans, IReadOnlyList<string> groups, bool ahead) => !OnlyByHabit(groups) ? []
        : plans.Where(item => item.Value.Asked > 0 && !Array.Exists(days, day => day.Habit == item.Key)).Select(item => $"{HabitLabel(item.Key)}: {Count([], item.Value, ahead)}");

    private static string Notes(HabitDay[] days)
    {
        if (days.Length != 1) return string.Empty;
        var notes = days[0].Habit.Logs.Where(log => log.Date == days[0].Date && !string.IsNullOrWhiteSpace(log.Note)).Select(log => AccountPicture.Line(log.Note, 200)).ToArray();
        var skipped = !days[0].Done && days[0].Habit.Logs.Any(log => log.Date == days[0].Date && log.Value == 0) ? " skipped" : string.Empty;
        return skipped + (notes.Length == 0 ? string.Empty : " note: " + string.Join(" / ", notes));
    }

    private static IEnumerable<(string Order, string Label)> Keys(HabitDay day, string group, int weekStart, TimeZoneInfo zone) => group switch
    {
        "habit" => [($"{day.Habit.Position ?? int.MaxValue:D10}{day.Habit.Id}", HabitLabel(day.Habit))],
        "weekday" => [((((int)day.Date.DayOfWeek - weekStart + 7) % 7).ToString(Text), day.Date.DayOfWeek.ToString())],
        "week" => [(HabitRecords.WeekStart(day.Date, weekStart).ToString("yyyy-MM-dd", Text), "week of " + AccountPicture.Date(HabitRecords.WeekStart(day.Date, weekStart)))],
        "month" => [(day.Date.ToString("yyyy-MM", Text), day.Date.ToString("yyyy-MM", Text))],
        "tag" => day.Habit.Tags.Count == 0 ? [("~", "no tag")] : day.Habit.Tags.Select(tag => (tag.Name, AccountPicture.Line(tag.Name, 60))),
        "hour" => day.Habit.Logs.Where(log => log.Date == day.Date && log.Value > 0)
            .Select(log => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(log.CreatedAtUtc, DateTimeKind.Utc), zone))
            .Where(at => DateOnly.FromDateTime(at) == day.Date).Select(at => (at.ToString("HH", Text), at.ToString("HH", Text) + ":00")).Distinct(),
        _ => [(day.Date.ToString("yyyy-MM-dd", Text), AccountPicture.Date(day.Date))]
    };
}
