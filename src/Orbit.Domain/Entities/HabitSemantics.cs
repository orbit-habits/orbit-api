using System.Text.RegularExpressions;
using Orbit.Domain.Common;

namespace Orbit.Domain.Entities;

public static partial class HabitSemantics
{
    public static bool HasNegatedName(string? title) => !string.IsNullOrWhiteSpace(title) && NegatedName().IsMatch(title);

    public static AppError? ValidatePolarity(string? title, bool isBadHabit) =>
        isBadHabit && HasNegatedName(title) ? DomainErrors.BadHabitNegatedName : null;

    /// <summary>
    /// True when a sub-habit made with its parent takes the bad-habit mark of it. A name such as "no sugar" already says
    /// the opposite, so that sub-habit stays a normal one.
    /// </summary>
    public static bool TakesBadHabitMark(Habit? parent, string? title) => parent is { IsBadHabit: true } && !HasNegatedName(title);

    [GeneratedRegex(@"^[\s\p{P}\p{S}\uFE0F]*(?:não|nao|sem|parar\s+de|evitar|don['’]t|do\s+not|stop|avoid|without|not|no)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedName();
}
