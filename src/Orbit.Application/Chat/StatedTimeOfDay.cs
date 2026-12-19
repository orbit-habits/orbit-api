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

    [GeneratedRegex(@"\b(?:(?<late>late (?:in the )?afternoons?|end of (?:the )?afternoon|(?:fim|final|finzinho|finalzinho) d[aeo] tarde|(?:de|a|na|pela) tardinha|tardezinha)|(?<morning>mornings?|manhas?|manhazinha|(?<!(?:dormir|deitar) )(?:todo dia|todos os dias) cedo(?! (?:dormir|deitar)))|(?<noon>noon|midday|ao meio dia)|(?<afternoon>afternoons?|(?:de|a|da|as|na|pela|toda|cada) tardes?)|(?<evening>evenings?|tonight|nightly|at night|(?:every|each) night|(?:de|a|da|as|na|pela|toda|cada) noites?))\b", RegexOptions.CultureInvariant)]
    private static partial Regex PartOfDay();

    [GeneratedRegex(@"\b(?:(?:good|boa) (?:morning|afternoon|evening|night|tarde|noite)|(?:morning|afternoon|evening|night) routine|rotina (?:da|de) (?:manha|tarde|noite)|(?:until|till|ate) (?:(?:the|a|o|de|da|tomorrow|amanha) )*(?:morning|afternoon|evening|night|manha|tarde|noite))\b", RegexOptions.CultureInvariant)]
    private static partial Regex OtherUse();
}
