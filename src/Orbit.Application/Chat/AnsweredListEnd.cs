using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orbit.Domain.Entities;

namespace Orbit.Application.Chat;

/// <summary>
/// A message that only names one end of a list, such as "keep the first four" or "os 2 últimos". When the change list
/// splits one same-title group into a delete and an edit of other sizes, the code gives the change of that size that end
/// of the group and the other change the rest, never the model.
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
        var answer = Answer().Match(HabitNameMatcher.Normalize(message ?? string.Empty));
        if (!answer.Success || groups is null || Only(changes, "bulk_delete_habits") is not { } removal
            || Only(changes, "bulk_update_habits") is not { } edit)
            return changes;
        var count = NumberOf(answer.Groups["count"].Value);
        var (removed, edited) = (Records(removal.Arguments), Records(edit.Arguments));
        var all = removed.Concat(edited).ToHashSet();
        var group = groups.FirstOrDefault(set => set.Length == removed.Length + edited.Length && all.SetEquals(set.Select(habit => habit.Id)));
        var sized = answer.Groups["delete"].Success ? removed.Length : answer.Groups["keep"].Success ? edited.Length : count;
        if (group is null || removed.Length == edited.Length || sized != count || (count != removed.Length && count != edited.Length))
            return changes;
        var ids = group.Select(habit => habit.Id).ToArray();
        var end = answer.Groups["end"].Value;
        var named = end == "last" || end.StartsWith("ultim", StringComparison.Ordinal) ? ids[^count..] : ids[..count];
        var rest = ids.Except(named).ToArray();
        var (deleted, kept) = count == removed.Length ? (named, rest) : (rest, named);
        if (deleted.ToHashSet().SetEquals(removed) || With(edit, kept, ids) is not { } rewritten
            || With(removal, deleted, ids) is not { } replaced)
            return changes;
        return [.. changes.Select(change => change == removal ? replaced : change == edit ? rewritten : change)];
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
