using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Commands;

/// <summary>
/// Requests that change the time or the days of a habit that they name, such as "walk at 19:00 from now on". The model can create a
/// second habit with that title, or read the habit and end the turn, and neither one changes the habit.
/// </summary>
public partial class ProcessUserChatCommandHandler
{
    /// <summary>
    /// The calls of a round, with an edit of the stored habit in place of a create with its title. The message names that one habit and
    /// states the new time or days, so the server writes the edit itself with the stated values only. A message that asks for one more
    /// habit or for a reminder keeps the create, and <see cref="ExistingTitleRefusal"/> decides it.
    /// </summary>
    private static IReadOnlyList<AiToolCall> WithTheEditOfAnExistingHabit(IReadOnlyList<AiToolCall> calls, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (request.BlockAnswer is not null || request.History is { Count: > 0 } || !calls.Any(call => call.Name is "create_habit" or "bulk_create_habits")
            || AsksForMore().IsMatch(HabitNameMatcher.Normalize(request.Message)))
            return calls;
        return [.. calls.Select(call => EditOfExistingHabit(call, request, results) ?? call)];
    }

    private static AiToolCall? EditOfExistingHabit(AiToolCall call, ProcessUserChatCommand request, ToolExecutionAccumulator results)
    {
        if (OnlyNewHabit(call.Name, call.Args) is not { } created || JsonArgumentParser.GetOptionalString(created, "title") is not { Length: > 0 } title
            || !HabitNameMatcher.MentionsTitle(request.Message, title)
            || results.AllHabits.Where(habit => habit.UserId == request.UserId && !habit.IsCompleted
                && HabitNameMatcher.TitleKey(habit.Title) == HabitNameMatcher.TitleKey(title)).ToArray() is not [var existing])
            return null;
        var updates = StatedValues(created, request.Message);
        if (updates.Count == 0)
            return null;
        var args = new JsonObject
        {
            [ChangeDeclarations.ActionsArgument] = new JsonArray("edit"),
            ["filter"] = new JsonObject { ["habit_ids"] = new JsonArray(existing.Id.ToString()) },
            ["updates"] = updates
        };
        if (call.Args.TryGetProperty(TerminalWriteDirective.CompleteArgument, out var complete))
            args[TerminalWriteDirective.CompleteArgument] = JsonNode.Parse(complete.GetRawText());
        return call with { Name = "bulk_update_habits", Args = JsonSerializer.SerializeToElement(args) };
    }

    /// <summary>The schedule and the time of a new habit that the message states. A value that only the model suggests is left out.</summary>
    private static JsonObject StatedValues(JsonElement created, string message)
    {
        var values = JsonNode.Parse(created.GetRawText())!.AsObject();
        var stated = StatedSchedule.Fields(message, creates: true, field => values[field]);
        if (TimeOnly.TryParse(values["due_time"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var time) && StatedTimeOfDay.StatesClockTime(message, time))
            stated.Add("due_time");
        return new JsonObject(stated.Where(field => values[field] is not null).Order(StringComparer.Ordinal)
            .Select(field => KeyValuePair.Create(field, values[field]!.DeepClone()))!);
    }

    /// <summary>The habit of a create of one habit, or <c>null</c> for another call.</summary>
    private static JsonElement? OnlyNewHabit(string kind, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        if (kind == "create_habit") return args;
        return kind == "bulk_create_habits" && args.TryGetProperty("habits", out var habits) && habits.ValueKind == JsonValueKind.Array
            && habits.GetArrayLength() == 1 && habits[0].ValueKind == JsonValueKind.Object ? habits[0] : null;
    }

    /// <summary>
    /// True when the message asks to change the time or the days of a habit that it names. A read in the first round is a lookup for
    /// that change, so it does not end the turn.
    /// </summary>
    private static bool AsksToChangeANamedHabit(ProcessUserChatCommand request, ToolExecutionAccumulator results) =>
        !request.Message.Contains('?') && (StatedSchedule.NamesSchedule(request.Message) || StatedTimeOfDay.StatesClockTime(request.Message))
        && ChangeWord().IsMatch(HabitNameMatcher.Normalize(request.Message))
        && NamedHabitWords.Name(request.Message, results.AllHabits.Where(habit => habit.UserId == request.UserId).Select(habit => habit.Title));

    [GeneratedRegex(@"\b(?:another|new|second|extra|also|more|outr[oa]|nov[oa]|segund[oa] habito|tambem|remind\w*|lembr\w*)\b", RegexOptions.CultureInvariant)]
    private static partial Regex AsksForMore();

    [GeneratedRegex(@"\b(?:change|update|move|set|switch|only|just|from now on|mud[ae]|mudar|ajust[ae]|troc[ae]|pass[ae]|deix[ae]|coloc[ae]|bot[ae]|so|apenas|somente|agora)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ChangeWord();
}
