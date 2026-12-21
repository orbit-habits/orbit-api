using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orbit.Application.Chat;

/// <summary>
/// Reads the schedule that an English or Portuguese message states: a count for each period, an interval or named
/// weekdays. A schedule field is stated only when the message gives the value that the write holds.
/// </summary>
internal static partial class StatedSchedule
{
    /// <summary>
    /// A property, so that no mutant is static. A static mutant runs each test and the mutation job passes its time limit:
    /// https://stryker-mutator.io/docs/mutation-testing-elements/static-mutants/
    /// </summary>
    private static Dictionary<string, string> Weekdays => new(StringComparer.Ordinal)
    {
        ["Monday"] = "monday mondays mon segunda segundas seg 2a 2as weekday weekdays uteis",
        ["Tuesday"] = "tuesday tuesdays tue tues tu terca tercas ter 3a 3as weekday weekdays uteis",
        ["Wednesday"] = "wednesday wednesdays wed quarta quartas qua 4a 4as weekday weekdays uteis",
        ["Thursday"] = "thursday thursdays thu thurs th quinta quintas qui 5a 5as weekday weekdays uteis",
        ["Friday"] = "friday fridays fri sexta sextas sex 6a 6as weekday weekdays uteis",
        ["Saturday"] = "saturday saturdays sat sabado sabados sab weekend weekends",
        ["Sunday"] = "sunday sundays sun domingo domingos dom weekend weekends"
    };

    /// <summary>Each form that names one weekday and no other: a group word such as weekdays and an ambiguous word such as ter are left out.</summary>
    private static Dictionary<string, string> UniqueWeekdays => new(StringComparer.Ordinal)
    {
        ["Monday"] = "monday mondays mon segunda segundas seg 2a 2as",
        ["Tuesday"] = "tuesday tuesdays tue tues terca tercas 3a 3as",
        ["Wednesday"] = "wednesday wednesdays wed quarta quartas qua 4a 4as",
        ["Thursday"] = "thursday thursdays thu thurs quinta quintas qui 5a 5as",
        ["Friday"] = "friday fridays fri sexta sextas sex 6a 6as",
        ["Saturday"] = "saturday saturdays sat sabado sabados sab",
        ["Sunday"] = "sunday sundays sun domingo domingos dom"
    };

    /// <summary>The weekdays that the message names one by one, in the order of the week, from Monday to Sunday.</summary>
    internal static string[] NamedWeekdays(string message)
    {
        var words = Words(message).Split(' ');
        return [.. UniqueWeekdays.Where(day => day.Value.Split(' ').Any(words.Contains)).Select(day => day.Key)];
    }

    /// <summary>True when the message writes each of these weekdays by its Portuguese number, from 2a for Monday to 6a for Friday.</summary>
    internal static bool NumbersEachWeekday(string message, IEnumerable<string> days)
    {
        var words = Words(message).Split(' ');
        return days.All(day => UniqueWeekdays[day].Split(' ').Any(form => char.IsAsciiDigit(form[0]) && words.Contains(form)));
    }

    /// <summary>True when the message states a count for each period, such as once a week.</summary>
    internal static bool StatesCount(string message) => CountForEachPeriod().IsMatch(Words(message));

    /// <summary>
    /// True when the message is one activity, a comma and a word that says daily, such as "vitaminas de manha, diario". With two
    /// activities before it, diario can name a journal, so the message keeps both readings.
    /// </summary>
    internal static bool ClosesOneActivityWithDaily(string message)
    {
        var parts = message.Split(ActivitySeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && HabitNameMatcher.Normalize(parts[1]) is "diario" or "diaria" or "diariamente" or "daily" or "todo dia" or "todos os dias" or "every day";
    }

    private static string[] ActivitySeparators => [",", ";", "\n", "+", "/", " and ", " e "];

    internal static HashSet<string> Fields(string message, bool creates, Func<string, JsonNode?> value)
    {
        var text = Words(message);
        var unit = value("frequency_unit")?.ToString();
        var quantity = Number(value("frequency_quantity")) ?? 1;
        bool? flexible = bool.TryParse(value("is_flexible")?.ToString(), out var flag) ? flag : creates ? false : null;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        if ((flexible != false || quantity == 1) && States(CountForEachPeriod(), text, unit, quantity))
            fields.UnionWith(["frequency_unit", "frequency_quantity", "is_flexible"]);
        if (flexible != true && States(Interval(), text, unit, quantity))
            fields.UnionWith(["frequency_unit", "frequency_quantity"]);
        if (value("days") is JsonArray named && NamesEach(text, named.Select(day => $"{day}")))
            fields.UnionWith(["days", "frequency_unit", "frequency_quantity"]);
        if (Number(value("interval_weeks")) is { } weeks && States(Interval(), text, "Week", weeks))
            fields.Add("interval_weeks");
        return fields;
    }

    /// <summary>
    /// True when the message names each weekday that the write holds, each weekday that it adds or each weekday that it
    /// removes. A habit with no weekday runs on each of the seven.
    /// </summary>
    internal static bool NamesWeekdayChange(string message, IEnumerable<DayOfWeek> current, IReadOnlyCollection<DayOfWeek> proposed)
    {
        var before = current.ToArray() is { Length: > 0 } held ? held : Enum.GetValues<DayOfWeek>();
        var after = proposed.Count > 0 ? proposed : Enum.GetValues<DayOfWeek>();
        var text = Words(message);
        return new[] { proposed, after.Except(before), before.Except(after) }
            .Any(days => NamesEach(text, days.Select(day => day.ToString())));
    }

    /// <summary>
    /// True when the message states a schedule: a weekday, a count for each period, an interval or a daily word. It does not
    /// say that the schedule is the one that a write holds (<see cref="Fields"/> does).
    /// </summary>
    internal static bool NamesSchedule(string message)
    {
        var text = Words(message);
        var words = text.Split(' ');
        return Weekdays.Values.Any(forms => forms.Split(' ').Any(words.Contains))
            || CountForEachPeriod().IsMatch(text) || Interval().IsMatch(text) || DailyWord().IsMatch(text);
    }

    /// <summary>True when the message names today or tomorrow, which is the schedule of a one-time task.</summary>
    internal static bool NamesOneDay(string message) => OneDay().IsMatch(Words(message));

    private static string Words(string message) => HabitNameMatcher.Normalize(message)
        .Replace('\u00aa', 'a')
        .Replace("fim de semana", "weekend", StringComparison.Ordinal)
        .Replace("fins de semana", "weekend", StringComparison.Ordinal);

    private static int? Number(JsonNode? node) =>
        int.TryParse(node?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static bool States(Regex pattern, string text, string? unit, int quantity) =>
        pattern.Matches(text).Any(match => Unit(match.Groups["unit"].Value) == unit
            && Count(match.Groups["count"].Value) == quantity);

    /// <summary>True when the message names each of these weekdays.</summary>
    internal static bool NamesEachWeekday(string message, IEnumerable<string> days) => NamesEach(Words(message), days);

    private static bool NamesEach(string text, IEnumerable<string> days)
    {
        var words = text.Split(' ');
        var forms = Weekdays;
        var named = days.ToArray();
        return named.Length > 0 && named.All(day => forms.TryGetValue(day, out var listed) && listed.Split(' ').Any(words.Contains));
    }

    private static string Unit(string word) => word[0] switch
    {
        'd' => "Day",
        'w' or 's' => "Week",
        'm' => "Month",
        _ => "Year"
    };

    private static int? Count(string word) => word switch
    {
        "once" or "one" or "um" or "uma" => 1,
        "twice" or "other" or "dia nao" or "two" or "dois" or "duas" => 2,
        "three" or "tres" => 3,
        "four" or "quatro" => 4,
        "five" or "cinco" => 5,
        "six" or "seis" => 6,
        "seven" or "sete" => 7,
        _ => int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null
    };

    [GeneratedRegex(@"\b(?:(?<count>once|twice)|(?<count>\d{1,2}|one|two|three|four|five|six|seven|um|uma|dois|duas|tres|quatro|cinco|seis|sete)(?: ?(?:x|times?|vez|vezes|days?|dias?)|(?= (?:a|per|por) )))(?: (?:a|an|per|each|every|por|na|no|ao|a cada))? (?<unit>day|daily|week|weekly|month|monthly|year|yearly|dia|diarias|semana|semanais|semanalmente|mes|mensais|mensalmente|ano|anuais)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CountForEachPeriod();

    [GeneratedRegex(@"\b(?:daily|every day|each day|todo dia|todos os dias|diari[ao]s?|diariamente)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DailyWord();

    [GeneratedRegex(@"\b(?:today|tonight|tomorrow|tmrw|tmr|hoje|amanha)\b", RegexOptions.CultureInvariant)]
    private static partial Regex OneDay();

    [GeneratedRegex(@"\b(?:(?:every|cada) (?<count>other|\d{1,2}|two|three|four|dois|duas|tres|quatro) (?<unit>days?|weeks?|months?|years?|dias?|semanas?|mes|meses|anos?)|(?<unit>dia) sim (?:um )?(?<count>dia nao))\b", RegexOptions.CultureInvariant)]
    private static partial Regex Interval();
}
