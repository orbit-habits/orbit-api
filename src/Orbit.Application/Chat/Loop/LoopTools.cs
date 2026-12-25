using System.Reflection;
using System.Text.Json.Nodes;

namespace Orbit.Application.Chat.Loop;

/// <summary>
/// The tools that the model sees, from <c>tools.json</c>. The file says in one or two lines what a tool does and names
/// only the fields that the model can send. How to answer is never in a tool: it is in <see cref="LoopInstructions"/>.
/// </summary>
internal static class LoopTools
{
    public const string Withdraw = "withdraw_changes";
    private const string Fields = "...";
    private static readonly Lazy<IReadOnlyList<JsonObject>> Loaded = new(Load);

    public static IReadOnlyList<object> Declarations => Loaded.Value;
    public static IReadOnlySet<string> Names { get; } = new Lazy<HashSet<string>>(() =>
        Loaded.Value.Select(tool => tool["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal)).Value;

    private static IReadOnlyList<JsonObject> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Orbit.Application.Chat.Loop.tools.json")
            ?? throw new InvalidOperationException("The tool list is missing.");
        var file = JsonNode.Parse(stream)!.AsObject();
        var shared = file["$defs"]!.AsObject();
        var fields = shared["fields"]!.AsObject();
        ExpandFields(file, fields);
        return [.. file["tools"]!.AsArray().Select(tool => Declare(tool!.AsObject(), shared))];
    }

    private static JsonObject Declare(JsonObject tool, JsonObject shared)
    {
        var parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = tool["properties"]!.DeepClone(),
            ["required"] = tool["required"]?.DeepClone() ?? new JsonArray()
        };
        var used = new JsonObject();
        AddUsed(parameters, shared, used);
        if (used.Count > 0) parameters["$defs"] = used;
        return new JsonObject { ["name"] = tool["name"]!.DeepClone(), ["description"] = tool["description"]!.DeepClone(), ["parameters"] = parameters };
    }

    private static void AddUsed(JsonNode? node, JsonObject shared, JsonObject used)
    {
        if (node is JsonArray list)
            foreach (var item in list) AddUsed(item, shared, used);
        if (node is not JsonObject value) return;
        if (value["$ref"]?.GetValue<string>().Split('/')[^1] is { } name && !used.ContainsKey(name))
        {
            used[name] = shared[name]!.DeepClone();
            AddUsed(used[name], shared, used);
        }
        foreach (var field in value.ToArray()) AddUsed(field.Value, shared, used);
    }

    private static void ExpandFields(JsonNode? node, JsonObject fields)
    {
        if (node is JsonArray list)
            foreach (var item in list) ExpandFields(item, fields);
        if (node is not JsonObject value) return;
        if (value.Remove(Fields))
            foreach (var field in fields) value[field.Key] = field.Value!.DeepClone();
        foreach (var field in value.ToArray()) ExpandFields(field.Value, fields);
    }
}
