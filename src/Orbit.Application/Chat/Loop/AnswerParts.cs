using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Loop;

internal sealed record BuiltAnswer(IReadOnlyList<ChatResponsePart> Parts, IReadOnlyList<string>? Next);

/// <summary>Builds the parts that the app shows from the answer of the model. The rows of a block come from the account and never from the model.</summary>
internal sealed partial class AnswerParts(AccountRecords account, LoopTurn turn, IIssuedAiBlockStore questions, ILogger logger)
{
    private const int MostQuestions = 10;
    private const int MostNext = 2;
    /// <summary>The apps hide a longer message, because its button does not fit on a phone.</summary>
    private const int LongestNext = 40;

    public async Task<BuiltAnswer> BuildAsync(Guid userId, string answer, CancellationToken ct)
    {
        var parts = new List<ChatResponsePart>();
        IReadOnlyList<string>? next = null;
        foreach (var piece in AnswerText.Split(answer))
        {
            if (piece.Words is { } said) { parts.Add(new ChatTextPart(WithoutIds(said))); continue; }
            if (piece.Block is not { } block) { logger.LogWarning("The answer held a block that is not valid JSON"); continue; }
            if (Text(block, "block") == "next") { next = [.. Strings(block, "messages").Where(message => message.Length <= LongestNext).Take(MostNext)]; continue; }
            if (WithNoOptions(block) is { Length: > 0 } words) parts.Add(new ChatTextPart(words));
            var part = await BuildBlockAsync(userId, block, ct);
            if (part is null) logger.LogWarning("The answer held a block that the app cannot show: {Kind}", Text(block, "block"));
            else parts.Add(part);
        }
        return new(parts, next is { Count: > 0 } ? next : null);
    }

    private async Task<ChatResponsePart?> BuildBlockAsync(Guid userId, JsonElement block, CancellationToken ct) =>
        Text(block, "block") == "question" ? await QuestionAsync(userId, block, ct) : Read(block);

    /// <summary>A block that needs no store, so the person can see it while the answer still comes.</summary>
    public ChatBlockPart? Read(JsonElement block) => Text(block, "block") switch
    {
        "habits" => Habits(block),
        "goals" => Goals(block),
        "chart" => Chart(block),
        "card" => Text(block, "id") is { } id && turn.Cards.TryGetValue(id, out var card) ? new ChatBlockPart(card.Kind, card.Block) : null,
        _ => null
    };

    private ChatBlockPart? Habits(JsonElement block)
    {
        var byId = account.Habits.ToDictionary(habit => habit.Id);
        var chosen = Strings(block, "ids").Select(turn.Ids.Find).OfType<Guid>().Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
        return chosen.Length == 0 ? null : new ChatBlockPart("habitList", new HabitListCard(HabitListCardBuilder.ScopeAll, [.. chosen.Select(habit =>
            new HabitListCardItem(habit.Id.ToString(), habit.Title, string.IsNullOrWhiteSpace(habit.Emoji) ? null : habit.Emoji, 0, habit.IsBadHabit, Status(habit),
                habit.StartDate, habit.ParentHabitId, habit.ParentHabitId is { } parent ? byId.GetValueOrDefault(parent)?.Title : null,
                [.. habit.Tags.Select(tag => new HabitTagItem(tag.Id, tag.Name, tag.Color))]))]));
    }

    private string Status(Habit habit) =>
        account.Day.DoneTodayIds.Contains(habit.Id) || habit.IsCompleted ? HabitListCardBuilder.StatusDone
        : habit.Schedule == Domain.Enums.HabitSchedule.General ? HabitListCardBuilder.StatusGeneral
        : account.Day.OverdueIds.Contains(habit.Id) ? HabitListCardBuilder.StatusOverdue
        : account.Day.TodayIds.Contains(habit.Id) ? HabitListCardBuilder.StatusToday : HabitListCardBuilder.StatusNone;

    private ChatBlockPart? Goals(JsonElement block)
    {
        var ids = Strings(block, "ids").Select(turn.Ids.Find).OfType<Guid>().ToHashSet();
        var chosen = account.Goals.Where(goal => ids.Contains(goal.Id)).ToArray();
        return chosen.Length == 0 ? null : new ChatBlockPart("goalList", GoalListCardBuilder.Build(chosen, account.Today, account.User?.WeekStartDay ?? 1));
    }

    private static ChatBlockPart? Chart(JsonElement block)
    {
        if (!block.TryGetProperty("points", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var points = list.EnumerateArray().Select(Point).OfType<ChartPoint>().Take(ChartCard.MostPoints).ToArray();
        var kind = Text(block, "kind") is { } asked && ChartCard.Kinds.Contains(asked) ? asked : "bar";
        if (kind == "donut" && points.Any(point => point.Value < 0)) kind = "bar";
        return points.Length < 2 ? null : new ChatBlockPart(ChartCard.BlockKind, new ChartCard(kind, AccountPicture.Line(Text(block, "title"), 120),
            Text(block, "unit") is { Length: > 0 } unit ? AccountPicture.Line(unit, 24) : null, points));
    }

    private static ChartPoint? Point(JsonElement point) =>
        point.ValueKind == JsonValueKind.Object && point.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)
            ? new(AccountPicture.Line(Text(point, "label"), 60), number) : null;

    private static JsonElement[] Asked(JsonElement block) =>
        block.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Take(MostQuestions).ToArray() : [block];

    /// <summary>The questions that have nothing to tap. They show as words, so the person still sees them and types the answer.</summary>
    private static string? WithNoOptions(JsonElement block) => Text(block, "block") != "question" ? null
        : string.Join("\n\n", Asked(block).Where(question => Question(question, 0) is null).Select(Prompt).Where(prompt => prompt.Length > 0));

    private async Task<ChatResponsePart?> QuestionAsync(Guid userId, JsonElement block, CancellationToken ct)
    {
        var built = Asked(block).Select((question, index) => Question(question, index)).OfType<AiQuestion>().ToArray();
        if (built.Length == 0) return null;
        try
        {
            var issued = IssuedAiBlock.Create(userId, new AiBlockDefinition(AiBlockKinds.Question, string.Empty, [], [], Questions: built));
            await questions.AddAsync(issued, ct);
            return new ChatBlockPart(AiBlockKinds.Question, new AiQuestionBlock(issued.Id, built, issued.ExpiresAtUtc));
        }
        catch (ArgumentException exception)
        {
            logger.LogWarning(exception, "A question of the answer is shown as text");
            return new ChatTextPart(string.Join("\n\n", built.Select(question => question.Prompt + string.Concat((question.Options ?? []).Select(option => "\n- " + option.Label)))));
        }
    }

    private static string Prompt(JsonElement question) => AccountPicture.Line(Text(question, "prompt") ?? Text(question, "question"), 480);

    private static AiQuestion? Question(JsonElement question, int index)
    {
        var prompt = Prompt(question);
        var options = Strings(question, "options").Select(option => AccountPicture.Line(option, 110)).Where(option => option.Length > 0).Distinct(StringComparer.Ordinal)
            .Take(10).Select((label, place) => new AiQuestionOption($"o{place + 1}", label)).ToArray();
        if (prompt.Length == 0 || options.Length < 2) return null;
        var multiple = question.TryGetProperty("multiple", out var value) && value.ValueKind == JsonValueKind.True;
        return new AiQuestion($"q{index + 1}", multiple ? "multipleChoice" : "singleChoice", prompt, options, AllowFreeText: true);
    }

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static IEnumerable<string> Strings(JsonElement value, string name) => value.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
        ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!) : [];

    /// <summary>An ID is a name between the model and the server. It leaves the words when the model writes one.</summary>
    private string WithoutIds(string words) => IdMark().Replace(words, match => turn.Ids.Knows(match.Groups["id"].Value) ? string.Empty : match.Value);

    [GeneratedRegex(" ?[\\[(`]+(?<id>[0-9a-f]{8}(?:-[0-9a-f]{4}){0,3})[\\])`]+")]
    private static partial Regex IdMark();
}
