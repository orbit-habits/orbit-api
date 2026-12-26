using System.Globalization;
using System.Text.Json;
using Orbit.Application.Chat.Models;
using Orbit.Application.Common;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// Writes the answer of a question block as plain lines: each prompt, then its answer. The stored history keeps this
/// text, so a later turn of the model still reads each question. The person sees only the words of the answers, as the
/// card and the message of the live conversation show them.
/// </summary>
internal static class AiQuestionAnswerText
{
    private const string LegacyPrefix = "{\"form\":\"question\"";

    private sealed record StoredQuestionAnswer(IReadOnlyList<AiQuestion>? Questions, IReadOnlyList<AiQuestionAnswer>? Answers);

    public static string Render(IReadOnlyList<AiQuestion> questions, IReadOnlyList<AiQuestionAnswer> answers, string? locale)
    {
        var portuguese = LocaleHelper.IsPortuguese(locale);
        var blocks = questions.Select(question =>
            question.Prompt + "\n" + Answer(question, answers.FirstOrDefault(value => value.QuestionId == question.Id), portuguese));
        return string.Join("\n\n", blocks);
    }

    /// <summary>The words that the person sent for the answers: each answer label, in the order of the questions, as one list.</summary>
    public static string Words(IReadOnlyList<AiQuestion> questions, IReadOnlyList<AiQuestionAnswer> answers, string? locale)
    {
        var portuguese = LocaleHelper.IsPortuguese(locale);
        var labels = questions.SelectMany(question =>
            Labels(question, answers.FirstOrDefault(value => value.QuestionId == question.Id), portuguese)).ToArray();
        return labels.Length switch
        {
            0 => string.Empty,
            1 => labels[0],
            _ => string.Join(", ", labels[..^1]) + (portuguese || labels.Length == 2 ? " " : ", ") + (portuguese ? "e " : "and ") + labels[^1]
        };
    }

    /// <summary>The words of the answer of one of the cards when the content holds its plain lines, otherwise null.</summary>
    public static string? ReadAnswered(string? content, IEnumerable<(AiBlockDefinition Definition, AiBlockAnswer Answer)> cards, string? locale)
    {
        if (string.IsNullOrEmpty(content))
            return null;
        foreach (var (definition, answer) in cards)
        {
            if (definition.Questions is not { Count: > 0 } questions || answer.Answers is not { } answers)
                continue;
            if (content == Render(questions, answers, "en") || content == Render(questions, answers, "pt-BR"))
                return Words(questions, answers, locale);
        }
        return null;
    }

    public static bool IsStoredAnswer(ConversationDisplayTurn turn) =>
        turn.Role == "user" && turn.Content?.StartsWith(LegacyPrefix, StringComparison.Ordinal) == true;

    /// <summary>Returns the words of the answers for a message that an older version stored as the question JSON, and any other content unchanged.</summary>
    public static string? ReadStored(string? content, string? locale)
    {
        if (content is null || !content.StartsWith(LegacyPrefix, StringComparison.Ordinal))
            return content;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredQuestionAnswer>(content, ChatStreamEvent.SerializerOptions);
            return stored is { Questions: { Count: > 0 } questions, Answers: { } answers }
                ? Words(questions, answers, locale)
                : content;
        }
        catch (JsonException)
        {
            return content;
        }
    }

    private static readonly NumberFormatInfo EnglishNumbers = new() { NumberGroupSeparator = ",", NumberDecimalSeparator = "." };
    private static readonly NumberFormatInfo PortugueseNumbers = new() { NumberGroupSeparator = ".", NumberDecimalSeparator = "," };

    private static IEnumerable<string> Labels(AiQuestion question, AiQuestionAnswer? value, bool portuguese)
    {
        if (value is null)
            yield break;
        foreach (var option in question.Options?.Where(option => value.SelectedIds?.Contains(option.Id) == true) ?? [])
            yield return option.Label;
        if (value.Number is { } number)
        {
            var text = number.ToString("#,##0.############################", portuguese ? PortugueseNumbers : EnglishNumbers);
            yield return question.Type == "slider" && question.Unit is { } unit ? text + " " + unit : text;
        }
        if (value.Boolean is { } flag)
            yield return flag ? (portuguese ? "Sim" : "Yes") : (portuguese ? "Não" : "No");
        if (!string.IsNullOrWhiteSpace(value.FreeText))
            yield return value.FreeText.Trim();
    }

    private static string Answer(AiQuestion question, AiQuestionAnswer? value, bool portuguese)
    {
        if (value is null)
            return string.Empty;
        if (value.Boolean is { } flag)
            return flag ? (portuguese ? "Sim" : "Yes") : (portuguese ? "Não" : "No");
        if (value.Number is { } number)
        {
            var text = number.ToString("0.##", CultureInfo.InvariantCulture);
            return question.Type == "slider" && question.Unit is { } unit ? text + " " + unit : text;
        }
        var labels = question.Options?.Where(option => value.SelectedIds?.Contains(option.Id) == true)
            .Select(option => option.Label) ?? [];
        return string.Join(", ", labels.Concat(string.IsNullOrWhiteSpace(value.FreeText) ? [] : new[] { value.FreeText }));
    }
}
