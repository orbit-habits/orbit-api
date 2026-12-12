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
    private static readonly Dictionary<string, string[]> Weekdays = new(StringComparer.Ordinal)
    {
        ["Monday"] = ["monday", "mondays", "mon", "segunda", "segundas", "weekday", "weekdays", "uteis"],
        ["Tuesday"] = ["tuesday", "tuesdays", "tue", "tues", "terca", "tercas", "weekday", "weekdays", "uteis"],
        ["Wednesday"] = ["wednesday", "wednesdays", "wed", "quarta", "quartas", "weekday", "weekdays", "uteis"],
        ["Thursday"] = ["thursday", "thursdays", "thu", "thurs", "quinta", "quintas", "weekday", "weekdays", "uteis"],
        ["Friday"] = ["friday", "fridays", "fri", "sexta", "sextas", "weekday", "weekdays", "uteis"],
        ["Saturday"] = ["saturday", "saturdays", "sat", "sabado", "sabados", "weekend", "weekends"],
        ["Sunday"] = ["sunday", "sundays", "sun", "domingo", "domingos", "weekend", "weekends"]
    };

    internal static HashSet<string> Fields(string message, bool creates, Func<string, JsonNode?> value)
    {
        var text = HabitNameMatcher.Normalize(message)
            .Replace("fim de semana", "weekend", StringComparison.Ordinal)
            .Replace("fins de semana", "weekend", StringComparison.Ordinal);
        var unit = value("frequency_unit")?.ToString();
        var quantity = Number(value("frequency_quantity")) ?? 1;
        bool? flexible = bool.TryParse(value("is_flexible")?.ToString(), out var flag) ? flag : creates ? false : null;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        if ((flexible != false || quantity == 1) && States(CountForEachPeriod(), text, unit, quantity))
            fields.UnionWith(["frequency_unit", "frequency_quantity", "is_flexible"]);
        if (flexible != true && States(Interval(), text, unit, quantity))
            fields.UnionWith(["frequency_unit", "frequency_quantity"]);
        if (NamesEach(text, value("days")))
            fields.UnionWith(["days", "frequency_unit", "frequency_quantity"]);
        if (Number(value("interval_weeks")) is { } weeks && States(Interval(), text, "Week", weeks))
            fields.Add("interval_weeks");
        return fields;
    }

    private static int? Number(JsonNode? node) =>
        int.TryParse(node?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static bool States(Regex pattern, string text, string? unit, int quantity) =>
        pattern.Matches(text).Any(match => Unit(match.Groups["unit"].Value) == unit
            && Count(match.Groups["count"].Value) == quantity);

    private static bool NamesEach(string text, JsonNode? days)
    {
        var words = text.Split(' ');
        return days is JsonArray { Count: > 0 } named && named.All(day =>
            Weekdays.TryGetValue(day?.ToString() ?? string.Empty, out var forms) && forms.Any(words.Contains));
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

    [GeneratedRegex(@"\b(?:(?<count>once|twice)|(?<count>\d{1,2}|one|two|three|four|five|six|seven|um|uma|dois|duas|tres|quatro|cinco|seis|sete) ?(?:x|times?|vez|vezes|days?|dias?))(?: (?:a|an|per|each|every|por|na|no|ao|a cada))? (?<unit>day|daily|week|weekly|month|monthly|year|yearly|dia|semana|semanalmente|mes|mensalmente|ano)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CountForEachPeriod();

    [GeneratedRegex(@"\b(?:(?:every|cada) (?<count>other|\d{1,2}|two|three|four|dois|duas|tres|quatro) (?<unit>days?|weeks?|months?|years?|dias?|semanas?|mes|meses|anos?)|(?<unit>dia) sim (?:um )?(?<count>dia nao))\b", RegexOptions.CultureInvariant)]
    private static partial Regex Interval();
}
