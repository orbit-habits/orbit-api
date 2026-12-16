using System.Text.Json;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public static class BulkToolRepeatGuard
{
    /// <summary>The call of a kind from which a round sends the second call of that kind back.</summary>
    public const int Threshold = 2;

    /// <summary>The count of equal calls, over the rounds of one turn, from which the call is a loop.</summary>
    public const int RepeatAcrossRounds = 3;

    private static readonly IReadOnlyDictionary<string, string> BulkAlternatives =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["create_habit"] = "bulk_create_habits",
            ["create_sub_habit"] = "bulk_create_habits",
            ["update_habit"] = "bulk_update_habits",
            ["update_checklist"] = "bulk_update_habits",
            ["log_habit"] = "bulk_log_habits",
            ["skip_habit"] = "bulk_skip_habits",
            ["delete_habit"] = "bulk_delete_habits"
        };

    internal static bool IsBulkAlternative(string singleTool, string bulkTool) =>
        BulkAlternatives.TryGetValue(singleTool, out var alternative)
        && (string.Equals(alternative, bulkTool, StringComparison.OrdinalIgnoreCase)
            || alternative == "bulk_update_habits" && bulkTool == "bulk_reschedule_habits");

    /// <summary>
    /// The calls of this round that run beside an earlier call of their kind. The first listed call of a kind stays, and each later
    /// call returns the tool that holds its kind, whatever the arguments are. A kind in <paramref name="exemptKinds"/> went over the item cap, so
    /// its second call is the rest that the model sends. A call that repeats <see cref="RepeatAcrossRounds"/> calls of earlier rounds with
    /// the same tool and equal arguments, the habit ignored, is a loop and returns the tool of its kind too. The habit creation kind joins in
    /// <c>CoalesceCreateCalls</c>, so it is no redirect.
    /// </summary>
    public static IReadOnlyDictionary<string, string> FindRedirects(
        IReadOnlyList<AiToolCall> calls,
        IReadOnlyList<AiToolCall>? previousCalls = null,
        IReadOnlySet<string>? exemptKinds = null)
    {
        var redirects = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kind in calls.Where(WriteArrayForms.IsListable).GroupBy(call => WriteArrayForms.KindOf(call.Name), StringComparer.Ordinal)
            .Where(kind => exemptKinds?.Contains(kind.Key) != true))
        {
            foreach (var call in kind.Skip(Threshold - 1))
                redirects[call.Id] = kind.Key;
            foreach (var call in kind.Where(call => (previousCalls ?? []).Count(previous => previous.Name == call.Name
                && HaveEquivalentMutationArguments(previous.Args, call.Args)) >= RepeatAcrossRounds - 1))
                redirects[call.Id] = kind.Key;
        }
        return redirects;
    }

    private static bool HaveEquivalentMutationArguments(JsonElement left, JsonElement right) =>
        HaveEquivalentJson(left, right, ignoreHabitId: true);

    private static bool HaveEquivalentJson(JsonElement left, JsonElement right, bool ignoreHabitId = false)
    {
        if (left.ValueKind != right.ValueKind)
            return false;

        if (left.ValueKind == JsonValueKind.Object)
        {
            var leftProperties = left.EnumerateObject()
                .Where(property => !ignoreHabitId || property.Name != "habit_id")
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .ToArray();
            var rightProperties = right.EnumerateObject()
                .Where(property => !ignoreHabitId || property.Name != "habit_id")
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .ToArray();
            return leftProperties.Length == rightProperties.Length
                && leftProperties.Zip(rightProperties).All(pair =>
                    pair.First.Name == pair.Second.Name
                    && HaveEquivalentJson(pair.First.Value, pair.Second.Value));
        }

        if (left.ValueKind == JsonValueKind.Array)
        {
            var leftItems = left.EnumerateArray().ToArray();
            var rightItems = right.EnumerateArray().ToArray();
            return leftItems.Length == rightItems.Length
                && leftItems.Zip(rightItems).All(pair => HaveEquivalentJson(pair.First, pair.Second));
        }

        return left.GetRawText() == right.GetRawText();
    }
}
