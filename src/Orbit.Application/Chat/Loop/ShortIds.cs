using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orbit.Application.Chat.Loop;

/// <summary>
/// The model reads and writes the first 8 characters of an ID in place of the 36 characters, so a change of many items is
/// shorter, faster and has fewer copy errors. An ID that starts like an earlier one keeps more of its groups, so one short
/// ID names one item. The full ID comes back before a tool or a block reads it.
/// </summary>
internal sealed partial class ShortIds
{
    private static readonly int[] Lengths = [8, 13, 18, 23];
    private readonly ConcurrentDictionary<string, string> _full = new(StringComparer.OrdinalIgnoreCase);

    public string Of(Guid id)
    {
        var full = id.ToString();
        foreach (var length in Lengths)
            if (_full.GetOrAdd(full[..length], full) == full) return full[..length];
        return full;
    }

    public string Shorten(string text) => FullId().Replace(text, match => Of(Guid.Parse(match.Value)));

    public JsonElement Restore(JsonElement arguments) => JsonSerializer.SerializeToElement(Restore(JsonNode.Parse(arguments.GetRawText())));

    /// <summary>Reports whether an object of the arguments names a field two times. No one can tell which value the model means.</summary>
    public static bool RepeatsAField(JsonElement arguments) => arguments.ValueKind switch
    {
        JsonValueKind.Object => arguments.EnumerateObject().GroupBy(field => field.Name, StringComparer.Ordinal).Any(same => same.Count() > 1 || RepeatsAField(same.First().Value)),
        JsonValueKind.Array => arguments.EnumerateArray().Any(RepeatsAField),
        _ => false
    };

    public Guid? Find(string? id) => Guid.TryParse(id is not null && _full.TryGetValue(id, out var full) ? full : id, out var found) ? found : null;

    public bool Knows(string id) => _full.ContainsKey(id);

    private JsonNode? Restore(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var name in item.Select(field => field.Key).ToArray())
                    if (item[name] is JsonValue value) item[name] = Restore(value);
                    else Restore(item[name]);
                return item;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                    if (list[index] is JsonValue value) list[index] = Restore(value);
                    else Restore(list[index]);
                return list;
            case JsonValue value when value.TryGetValue<string>(out var text) && _full.TryGetValue(text, out var full):
                return JsonValue.Create(full);
            default:
                return node?.DeepClone();
        }
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex FullId();
}
