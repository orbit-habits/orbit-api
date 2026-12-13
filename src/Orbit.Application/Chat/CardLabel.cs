namespace Orbit.Application.Chat;

/// <summary>
/// The labels that the server writes on a card from a habit title, and the match of a title against them. A long title is
/// cut to the cap of its card form, so a full-title match on assistant or card text answers "no". <see cref="Shorten"/>
/// writes the cut and <see cref="Mentions"/> reads it, so the two cannot drift. <c>CardLabelTitleMatchGuardTests</c>
/// keeps every other full-title match on person text.
/// </summary>
public static class CardLabel
{
    /// <summary>A choice option label: <c>IssuedAiBlock</c> and the <c>ask</c> tool allow 20 characters.</summary>
    public const int ChoiceLabelMax = 20;

    /// <summary>A question option label: <c>AiQuestionRules</c> allows 120 characters.</summary>
    public const int QuestionLabelMax = 120;

    /// <summary>The title part of a question option with a place: 100, then " (10 of 10)", stay within <see cref="QuestionLabelMax"/>.</summary>
    public const int QuestionTitleWithPlaceMax = 100;

    /// <summary>The title part of a question option with a detail: 80, then a detail of 37 characters in parentheses, fill <see cref="QuestionLabelMax"/>.</summary>
    public const int QuestionTitleWithDetailMax = 80;

    private static readonly int[] Caps = [ChoiceLabelMax, QuestionTitleWithDetailMax, QuestionTitleWithPlaceMax, QuestionLabelMax];

    /// <summary>The text cut to <paramref name="max"/> characters, the last of them "…", or the text itself when it fits.</summary>
    public static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>
    /// The text names the title: <see cref="HabitNameMatcher.MentionsTitle"/> finds it, or the text holds the title cut to a
    /// cap that is shorter than the title. The cut is compared exactly, "…" included, so typed first words of a title do not name it.
    /// </summary>
    public static bool Mentions(string text, string title) =>
        HabitNameMatcher.MentionsTitle(text, title)
        || Caps.Any(cap => title.Length > cap && text.Contains(Shorten(title, cap), StringComparison.Ordinal));

    /// <summary>The label that a model wrote in its own <c>ask</c> arguments is the title. The server did not cut it, so the match is exact.</summary>
    public static bool NamesTitle(string label, string title) =>
        string.Equals(HabitNameMatcher.TitleKey(label), HabitNameMatcher.TitleKey(title), StringComparison.Ordinal);
}
