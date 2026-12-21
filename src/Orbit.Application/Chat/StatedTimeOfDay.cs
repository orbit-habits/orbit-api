using System.Globalization;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Orbit.Application.Chat;

/// <summary>
/// Reads the parts of the day that an English or Portuguese message names. Each part has the window of the clock times
/// that the person can mean by it, and the usual time that a create takes when the model sent none.
/// </summary>
internal static partial class StatedTimeOfDay
{
    internal sealed record Part(TimeOnly From, TimeOnly To, TimeOnly Usual)
    {
        public bool Holds(TimeOnly time) => time >= From && time <= To;
    }

    /// <summary>
    /// A property, so that no mutant is static. A static mutant runs each test and the mutation job passes its time limit:
    /// https://stryker-mutator.io/docs/mutation-testing-elements/static-mutants/
    /// </summary>
    private static (string Name, Part Part)[] Parts =>
    [
        ("morning", new(new(5, 0), new(11, 59), new(8, 0))),
        ("noon", new(new(11, 0), new(13, 0), new(12, 0))),
        ("afternoon", new(new(12, 0), new(18, 59), new(15, 0))),
        ("late", new(new(16, 0), new(19, 0), new(17, 0))),
        ("evening", new(new(18, 0), new(23, 59), new(20, 0)))
    ];

    internal static IReadOnlyList<Part> Named(string message)
    {
        var matches = PartOfDay().Matches(string.Join(' ', OtherUse().Split(HabitNameMatcher.Normalize(message))));
        return [.. Parts.Where(part => matches.Any(match => match.Groups[part.Name].Success)).Select(part => part.Part)];
    }

    /// <summary>
    /// True when the message states the clock time: <c>21:00</c>, <c>21h</c>, <c>21h30</c>, <c>9pm</c>, <c>9 p.m.</c>,
    /// <c>7:30 am</c>, <c>at 9 in the evening</c>, <c>9h da noite</c>, <c>9 da noite</c> or <c>21 horas</c>. A number with
    /// another meaning, such as "30 minutes before", "2x", "2a", "80 habits" or "1.18L", is no clock time.
    /// </summary>
    internal static bool StatesClockTime(string message, TimeOnly time) => ClockTimes(message).Contains(time);

    /// <summary>True when the message states any clock time.</summary>
    internal static bool StatesClockTime(string message) => ClockTimes(message).Count > 0;

    /// <summary>
    /// True when the message holds a number that can be a time: a clock time, or a number after a word such as "at" or
    /// "around". A count or an amount, such as "2 pills", "30 minutes" or "3x", is no time.
    /// </summary>
    internal static bool StatesTimeNumber(string message) =>
        StatesClockTime(message) || TimeNumber().IsMatch(Fold(message));

    private static HashSet<TimeOnly> ClockTimes(string message)
    {
        var times = new HashSet<TimeOnly>();
        foreach (Match match in ClockReading().Matches(Fold(message)))
        {
            var meridiem = match.Groups["meridiem"].Success ? match.Groups["meridiem"].Value[0] : '\0';
            var part = match.Groups["part"].Value;
            var marked = match.Groups["colon"].Success || match.Groups["h"].Success || match.Groups["clock"].Success;
            var hour = Hour(match.Groups["hour"].Value);
            if (!marked && meridiem == '\0' && part.Length == 0 || hour is null or > 24)
                continue;
            var minutes = match.Groups["colon"].Success ? match.Groups["colon"].Value : match.Groups["minutes"].Value;
            var minute = int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            times.Add(new TimeOnly(HourOf(hour.Value, meridiem, part), minute));
        }
        return times;
    }

    private static int HourOf(int hour, char meridiem, string part)
    {
        var night = part is "night" or "noite";
        var morning = meridiem == 'a' || part is "morning" or "manha" or "madrugada" || night && hour == 12;
        var afternoon = meridiem == 'p' || part is "afternoon" or "evening" or "tarde" || night && hour is >= 6 and < 12;
        if (hour > 12 || !morning && !afternoon)
            return hour % 24;
        return afternoon ? hour % 12 + 12 : hour % 12;
    }

    private static int? Hour(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        ? number
        : Array.IndexOf(HourWords, text) is >= 0 and var index ? index % 12 + 1 : null;

    /// <summary>The number words of English and Portuguese, in the order of 1 to 12 for each language.</summary>
    private static string[] HourWords =>
    [
        "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve",
        "um", "dois", "tres", "quatro", "cinco", "seis", "sete", "oito", "nove", "dez", "onze", "doze"
    ];

    private static string Fold(string message)
    {
        var folded = new StringBuilder();
        foreach (var character in message.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
                folded.Append(char.ToLowerInvariant(character));
        return folded.ToString();
    }

    [GeneratedRegex(@"(?<![\w.:,])(?<hour>\d{1,2}|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|um|dois|tres|quatro|cinco|seis|sete|oito|nove|dez|onze|doze)(?!\d)(?:(?::(?<colon>[0-5]\d)(?!\d))|\s*(?<h>h)(?<minutes>[0-5]\d)?(?![a-z\d])|\s*(?<clock>horas?|hrs?)(?![a-z]))?(?:\s*(?<meridiem>[ap])\.?m\.?(?![a-z])|\s+(?:in the|at|of the|da|de|na|pela|a)\s+(?<part>morning|afternoon|evening|night|manha|tarde|noite|madrugada)(?![a-z]))?", RegexOptions.CultureInvariant)]
    private static partial Regex ClockReading();

    [GeneratedRegex(@"(?:(?<![\w.:,])(?:at|around|about|by|before|after|until|till|as|das|ate|pelas|umas|antes das|depois das|por volta das|@)\s*\d|\d\s*o'?clock)", RegexOptions.CultureInvariant)]
    private static partial Regex TimeNumber();

    [GeneratedRegex(@"\b(?:(?<late>late (?:in the )?afternoons?|end of (?:the )?afternoon|(?:fim|final|finzinho|finalzinho) d[aeo] tarde|(?:de|a|na|pela) tardinha|tardezinha)|(?<morning>mornings?|manhas?|manhazinha|(?<!(?:dormir|deitar) )(?:todo dia|todos os dias) cedo(?! (?:dormir|deitar)))|(?<noon>noon|midday|ao meio dia)|(?<afternoon>afternoons?|(?:de|a|da|as|na|pela|toda|cada) tardes?)|(?<evening>evenings?|tonight|nightly|at night|(?:every|each) night|(?:de|a|da|as|na|pela|toda|cada) noites?))\b", RegexOptions.CultureInvariant)]
    private static partial Regex PartOfDay();

    [GeneratedRegex(@"\b(?:(?:good|boa) (?:morning|afternoon|evening|night|tarde|noite)|(?:morning|afternoon|evening|night) routine|rotina (?:da|de) (?:manha|tarde|noite)|(?:until|till|ate) (?:(?:the|a|o|de|da|tomorrow|amanha) )*(?:morning|afternoon|evening|night|manha|tarde|noite))\b", RegexOptions.CultureInvariant)]
    private static partial Regex OtherUse();
}
