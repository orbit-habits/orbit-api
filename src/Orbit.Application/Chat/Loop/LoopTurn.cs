using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat.Loop;

/// <summary>A change that waits for the approval of the person. <paramref name="Fingerprint"/> names the exact arguments that the store holds.</summary>
internal sealed record WaitingChange(PendingAgentOperation Preview, string Tool, string Fingerprint);

/// <summary>What one message of the person has produced so far.</summary>
internal sealed class LoopTurn(ShortIds ids)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };
    private const int MostOutputCharacters = 24_000;

    public ShortIds Ids { get; } = ids;
    /// <summary>The account at the start of this message.</summary>
    public AccountRecords? Account { get; set; }
    public List<string> Words { get; } = [];
    public List<WaitingChange> Waiting { get; } = [];
    public List<Guid> WithdrawnEarlier { get; } = [];
    public List<ActionResult> Actions { get; } = [];
    /// <summary>The codes of the changes that the server refused.</summary>
    public HashSet<string> Refusals { get; } = new(StringComparer.Ordinal);
    public List<AgentOperationResult> Operations { get; } = [];
    public List<AgentPolicyDenial> Denials { get; } = [];
    public Dictionary<string, QueryReadBlock> Cards { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The screens of the features that the model read about. The app shows a link to each one.</summary>
    public List<string> Surfaces { get; } = [];
    public HashSet<string> SentCalls { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Steps { get; } = new(StringComparer.Ordinal);
    public long Tokens { get; set; }
    /// <summary>The output limit cut the last round, so its text can stop in the middle and its calls did not run.</summary>
    public bool IsCut { get; set; }
    /// <summary>The cut left no words and no change, so there is no answer to give.</summary>
    public bool IsCutToNothing => IsCut && Words.Count == 0 && Waiting.Count == 0 && Actions.Count == 0;

    /// <summary>When the block that this message answers was claimed, or null for a message that answers no block.</summary>
    public DateTime? AnswerClaim { get; init; }

    /// <summary>The text of a tool output: JSON with short IDs and readable letters.</summary>
    public string Output(object value)
    {
        var text = JsonSerializer.Serialize(value, Json);
        if (text.Length > MostOutputCharacters) text = text[..MostOutputCharacters] + " ... The rest is cut. Ask for less.";
        return Ids.Shorten(text);
    }

    /// <summary>A tool output as JSON. An output that the limit cut is no JSON, so it reads as text.</summary>
    public static JsonElement Read(string output)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(output); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(output); }
    }

    public string AddCard(QueryReadBlock card)
    {
        var id = "card" + (Cards.Count + 1);
        Cards[id] = card;
        return id;
    }

    /// <summary>The open tasks that the waiting groups leave alone, and the items of those groups with no icon.</summary>
    public IReadOnlyList<string>? TasksOutside() => Account is { } account ? LooseTasks.Outside(account, Waiting, Ids) : null;
    public IReadOnlyList<PendingOperationSubItem>? TasksAlone() => Account is { } account ? LooseTasks.OnCard(account, Waiting) : null;
    public IReadOnlyList<string>? ItemsWithNoIcon() => LooseTasks.WithNoIcon(Waiting, Ids);

    /// <summary>Every change that waits now, in a few words, so that the model can compare them with the request.</summary>
    public IReadOnlyList<string> WaitingList() => [.. Waiting.Select(change =>
        $"{Ids.Of(change.Preview.Id)} {change.Tool}: " + string.Join("; ", (change.Preview.Items ?? []).Take(60).Select(Describe)))];

    private static string Describe(PendingOperationItem item) => AccountPicture.Line(item.EntityName, 80) + (item.RemovesData == true ? " (delete)" : string.Empty)
        + Fields(item);

    private static string Fields(PendingOperationItem item)
    {
        var fields = item.Fields.Where(field => field.NewValue is not null && field.Field is not ("title" or "emoji" or "habit_id"))
            .Take(8).Select(field => $"{field.Field}={AccountPicture.Line(field.NewValue, 60)}").ToArray();
        return fields.Length == 0 ? string.Empty : " {" + string.Join(", ", fields) + "}";
    }
}
