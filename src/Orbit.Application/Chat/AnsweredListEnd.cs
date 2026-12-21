using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat;

/// <summary>
/// A message that only names one end of a list, such as "keep the first four" or "os 2 últimos", or that names both ends, such
/// as "keep the first 4, so delete the last 2". When the change list splits one same-title group into a delete and an edit of
/// other sizes, the code gives the change of that size that end of the group and the other change the rest, never the model.
/// </summary>
internal static partial class AnsweredListEnd
{
    /// <summary>A number from two up, in digits or in words, of a normalized text.</summary>
    internal const string Count =
        @"(?:[2-9]|[1-9]\d|two|three|four|five|six|seven|eight|nine|ten|dois|duas|tres|quatro|cinco|seis|sete|oito|nove|dez)";

    private static readonly string[] Numbers =
        ["two|dois|duas", "three|tres", "four|quatro", "five|cinco", "six|seis", "seven|sete", "eight|oito", "nine|nove", "ten|dez"];

    public static IReadOnlyList<ProposedChange> Apply(IReadOnlyList<ProposedChange> changes, IReadOnlyList<Habit[]>? groups,
        string? message)
    {
        if (groups is null || message is null || Only(changes, "bulk_delete_habits") is not { } removal
            || Only(changes, "bulk_update_habits") is not { } edit)
            return changes;
        var (removed, edited) = (Records(removal.Arguments), Records(edit.Arguments));
        var all = removed.Concat(edited).ToHashSet();
        var group = groups.FirstOrDefault(set => set.Length == removed.Length + edited.Length && all.SetEquals(set.Select(habit => habit.Id)));
        if (group is null || removed.Length == edited.Length)
            return changes;
        var ids = group.Select(habit => habit.Id).ToArray();
        if (Deleted(HabitNameMatcher.Normalize(message), ids, removed.Length, edited.Length) is not { } deleted
            || deleted.ToHashSet().SetEquals(removed) || With(edit, [.. ids.Except(deleted)], ids) is not { } rewritten
            || With(removal, deleted, ids) is not { } replaced)
            return changes;
        return [.. changes.Select(change => change == removal ? replaced : change == edit ? rewritten : change)];
    }

    /// <summary>
    /// The records that the message leaves to a delete of <paramref name="removed"/> records beside an edit of
    /// <paramref name="edited"/>, or <c>null</c> when the message names no end that fits the two sizes.
    /// </summary>
    private static Guid[]? Deleted(string message, Guid[] ids, int removed, int edited)
    {
        Guid[] End(bool last, int count) => last ? ids[^count..] : ids[..count];
        var answer = Answer().Match(message);
        if (answer.Success)
        {
            var count = NumberOf(answer.Groups["count"].Value);
            var sized = answer.Groups["delete"].Success ? removed : answer.Groups["keep"].Success ? edited : count;
            if (sized != count || (count != removed && count != edited))
                return null;
            var last = answer.Groups["end"].Value is var end && (end == "last" || end.StartsWith("ultim", StringComparison.Ordinal));
            return count == removed ? End(last, count) : [.. ids.Except(End(last, count))];
        }
        var ends = OtherMembers.CountedEnd().Matches(message)
            .Select(match => (Last: match.Groups["last"].Success, Count: NumberOf(match.Groups["count"].Value))).ToArray();
        return ends.Length == 2 && ends[0].Last != ends[1].Last && ends.Any(end => end.Count == edited)
            && ends.FirstOrDefault(end => end.Count == removed) is { Count: > 0 } named ? End(named.Last, removed) : null;
    }

    internal static int NumberOf(string word) =>
        int.TryParse(word, out var digits) ? digits : Array.FindIndex(Numbers, names => names.Split('|').Contains(word)) + 2;

    internal static ProposedChange? Only(IReadOnlyList<ProposedChange> changes, string kind) =>
        changes.Where(change => change.Kind == kind && change.Arguments.ValueKind == JsonValueKind.Object).ToArray() is [var only] ? only : null;

    internal static Guid[] Records(JsonElement arguments)
    {
        var node = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        var values = node[BulkItemsArgument.Name] as JsonArray ?? node["habit_ids"] as JsonArray
            ?? (node["filter"] as JsonObject)?["habit_ids"] as JsonArray ?? [];
        return [.. values.Select(value => Guid.TryParse((value is JsonObject item ? item["habit_id"] : value)?.ToString(), out var id) ? id : Guid.Empty)];
    }

    /// <summary>The change on <paramref name="records"/>, or <c>null</c> when its items give the records different values.</summary>
    internal static ProposedChange? With(ProposedChange change, Guid[] records, Guid[] group)
    {
        var node = JsonNode.Parse(change.Arguments.GetRawText())!.AsObject();
        var ids = new JsonArray([.. records.Select(id => (JsonNode)id.ToString())]);
        if (node[BulkItemsArgument.Name] is JsonArray items)
        {
            var values = items.Select(item => item!.DeepClone().AsObject()).ToList();
            values.ForEach(value => value.Remove("habit_id"));
            if (values.Count == 0 || values.Any(value => !JsonNode.DeepEquals(value, values[0])))
                return null;
            node[BulkItemsArgument.Name] = new JsonArray([.. records.Select(id =>
            {
                var item = values[0].DeepClone().AsObject();
                item["habit_id"] = id.ToString();
                return (JsonNode)item;
            })]);
        }
        else if (change.Kind == "bulk_delete_habits")
        {
            node.Remove("filter");
            node["habit_ids"] = ids;
        }
        else
            node["filter"] = new JsonObject { ["habit_ids"] = ids };
        return change with
        {
            Arguments = JsonSerializer.SerializeToElement(node),
            Places = [.. records.Select(id => Array.IndexOf(group, id) + 1).Order()],
            KeptPlaces = null
        };
    }

    [GeneratedRegex(
        @"^(?:(?:yes|right|sim|isso) )?(?:(?<keep>keep|mantem|manter|mantenha|fica com) |(?<delete>delete|apaga|exclui|deleta) )?"
        + @"(?:(?:the|os|as) )?(?=(?:\w+ )?(?<end>first|last|primeir[oa]s|ultim[oa]s)\b)(?:(?:first|last|primeir[oa]s|ultim[oa]s) )?"
        + @"(?<count>" + Count + @")"
        + @"(?: (?:primeir[oa]s|ultim[oa]s))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Answer();
}
