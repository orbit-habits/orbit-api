using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;

namespace Orbit.Infrastructure.Services;

public sealed partial class AiProactiveCheckinMessageService(
    BudgetedAiCompletionClient aiClient,
    ILogger<AiProactiveCheckinMessageService> logger) : IProactiveCheckinMessageService
{
    internal const string SystemPrompt = TodayLine.Voice + "\n" + """
        Return only a JSON object with "text", the sentence, and "tasks", the n of each open task that the sentence talks about. For a group, give the n of one of its tasks. Give an empty array when it talks about none.
        """;

    private static readonly CultureInfo PortugueseCulture = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly CultureInfo EnglishCulture = CultureInfo.GetCultureInfo("en-US");

    internal sealed record Line(string? Text, int[]? Tasks);

    public async Task<ProactiveMessage?> GenerateAsync(ProactiveFacts facts, IReadOnlyList<DayTask> openTasks, string language,
        CancellationToken cancellationToken)
    {
        if (NamesTasks(facts.Trigger) && openTasks.Count == 0) return null;
        var prompt = BuildPrompt(facts, openTasks, language);
        try
        {
            var line = await TodayLine.WriteAsync(async feedback =>
            {
                try
                {
                    return Read(await aiClient.CompleteJsonAsync<Line>(SystemPrompt, prompt + feedback,
                        temperature: ProactiveRules.Temperature, purpose: "proactive_item", cancellationToken: cancellationToken),
                        facts, openTasks);
                }
                catch (JsonException) { return null; }
            }, problem => LineRefused(logger, facts.Trigger, problem));
            if (line is null) return null;
            var (label, action) = ActionOf(facts, language);
            return new(line.Text, label, action, line.Named);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GenerationFailed(logger, ex);
            return null;
        }
    }

    /// <summary>These moments are about the open tasks, so a sentence that names none says nothing.</summary>
    internal static bool NamesTasks(ProactiveTrigger trigger) => trigger is
        ProactiveTrigger.MorningPlan or ProactiveTrigger.EveningCheckin or ProactiveTrigger.RestartAfterMiss;

    private static TodayLineDraft<IReadOnlyList<string>>? Read(Line? line, ProactiveFacts facts, IReadOnlyList<DayTask> openTasks)
    {
        if (string.IsNullOrWhiteSpace(line?.Text)) return null;
        var text = AiPlainText.Normalize(line.Text);
        var indexes = (line.Tasks ?? []).Distinct().ToList();
        if (indexes.Exists(index => index < 0 || index >= openTasks.Count) || NamesTasks(facts.Trigger) && indexes.Count == 0)
            return new(text, [], "its tasks are not the n of open tasks");
        var tasks = indexes.ConvertAll(index => openTasks[index]);
        var titles = tasks.SelectMany(task => new[] { task.Title, task.Group }).Append(facts.GoalTitle)
            .Concat(facts.HabitTitles).OfType<string>().ToList();
        var numbers = tasks.Select(task => task.Time).OfType<TimeOnly>().Select(TodayLine.TimeForms)
            .Append(JsonSerializer.Serialize(NumbersFor(facts), TodayLine.Json));
        return new(text, NamesTasks(facts.Trigger) ? tasks.Select(task => task.Title).Distinct(StringComparer.Ordinal).ToList() : [],
            TodayLine.Problem(text, titles, numbers));
    }

    internal static string BuildPrompt(ProactiveFacts facts, IReadOnlyList<DayTask> openTasks, string language) => $"""
        Write ONLY in {LocaleHelper.GetAiLanguageName(language)}, also when the titles are in another language.
        The moment: {MomentOf(facts)}
        The facts (JSON): {JsonSerializer.Serialize(new
    {
        openTasks = openTasks.Select((task, n) => new
        {
            n,
            title = task.Title,
            group = task.Group,
            time = task.Time?.ToString("HH:mm", CultureInfo.InvariantCulture),
            late = task.IsLate ? true : (bool?)null
        }),
        numbers = NumbersFor(facts)
    }, TodayLine.Json)}
        """;

    private static object? NumbersFor(ProactiveFacts facts) => facts.Trigger switch
    {
        ProactiveTrigger.BusyCalendarDay => new { eventsToday = facts.TimedEventCount },
        ProactiveTrigger.GoalBehind => new { goal = facts.GoalTitle, state = facts.TrackingStatus },
        ProactiveTrigger.WeeklyReview => new
        {
            from = facts.PeriodFrom?.ToString("MMMM d", EnglishCulture),
            to = facts.PeriodTo?.ToString("MMMM d", EnglishCulture),
            done = facts.TotalCompletions,
            planned = facts.TotalScheduled,
            doneTheWeekBefore = facts.PreviousCompletions,
            habits = facts.WeekHabits?.Zip(facts.HabitTitles, (week, title) => new
            { title, daysDone = week.Done, daysPlanned = week.Scheduled, daysDoneTheWeekBefore = week.PreviousDone })
        },
        _ => null
    };

    private static string MomentOf(ProactiveFacts facts) => facts.Trigger switch
    {
        ProactiveTrigger.MorningPlan => "It is the morning. Say what is worth remembering today.",
        ProactiveTrigger.EveningCheckin => "It is the evening. Say what still fits before the day ends. It is fine to leave the rest for later.",
        ProactiveTrigger.RestartAfterMiss => "It is the morning after a quiet day. Offer one small and easy open thing to begin with, and say nothing about yesterday.",
        ProactiveTrigger.BusyCalendarDay => "It is the morning of a day with many events. Suggest one small open thing that fits between them. You may say how many events there are.",
        ProactiveTrigger.GoalBehind => "The goal in numbers needs a little attention. Name it by its meaning and suggest one small step this week.",
        ProactiveTrigger.WeeklyReview => "The week that ended is in numbers. Say one true thing about it that helps this week: a habit that went well, one that grew or one that slowed down. One or two of its numbers are welcome.",
        _ => throw new ArgumentOutOfRangeException(nameof(facts))
    };

    internal static (string Label, string Prompt) ActionOf(ProactiveFacts facts, string language)
    {
        var pt = LocaleHelper.IsPortuguese(language);
        var goal = string.IsNullOrWhiteSpace(facts.GoalTitle) ? string.Empty : $" \"{facts.GoalTitle}\"";
        return (facts.Trigger, pt) switch
        {
            (ProactiveTrigger.RestartAfterMiss, true) => ("Retomar um hábito", "Mostre meus hábitos de hoje e me ajude a escolher um passo pequeno para retomar."),
            (ProactiveTrigger.RestartAfterMiss, false) => ("Get back to a habit", "Show my habits for today and help me choose a small step to start again."),
            (ProactiveTrigger.EveningCheckin, true) => ("Ver hábitos de hoje", "Mostre os hábitos de hoje que ainda não registrei e me ajude a escolher um."),
            (ProactiveTrigger.EveningCheckin, false) => ("See today's habits", "Show today's habits I have not logged yet and help me pick one."),
            (ProactiveTrigger.BusyCalendarDay, true) => ("Organizar meu dia", "Veja meu calendário e meus hábitos de hoje e me ajude a escolher um passo que caiba no dia."),
            (ProactiveTrigger.BusyCalendarDay, false) => ("Shape my day", "Look at my calendar and habits for today and help me choose a step that fits."),
            (ProactiveTrigger.GoalBehind, true) => ("Ver próximo passo", $"Veja minha meta{goal} e me ajude a escolher o próximo passo com base no progresso atual."),
            (ProactiveTrigger.GoalBehind, false) => ("See next step", $"Look at my goal{goal} and help me choose the next step based on its current progress."),
            (ProactiveTrigger.WeeklyReview, true) => ("Rever minha semana", string.Create(PortugueseCulture, $"Mostre minha retrospectiva da semana de {facts.PeriodFrom:d 'de' MMMM} a {facts.PeriodTo:d 'de' MMMM}.")),
            (ProactiveTrigger.WeeklyReview, false) => ("Review my week", string.Create(EnglishCulture, $"Show my weekly retrospective from {facts.PeriodFrom:MMMM d} to {facts.PeriodTo:MMMM d}.")),
            (ProactiveTrigger.MorningPlan, true) => ("Ver meu dia", "Mostre meus hábitos previstos para hoje e me ajude a escolher por onde começar."),
            (ProactiveTrigger.MorningPlan, false) => ("See my day", "Show my scheduled habits for today and help me choose where to start."),
            _ => throw new ArgumentOutOfRangeException(nameof(facts))
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Today line refused for {Trigger} because {Reason}")]
    private static partial void LineRefused(ILogger logger, ProactiveTrigger trigger, string reason);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Today line generation failed; no line is shown for this moment")]
    private static partial void GenerationFailed(ILogger logger, Exception exception);
}
