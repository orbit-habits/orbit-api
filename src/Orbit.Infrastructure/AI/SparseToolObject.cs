using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.AI;

/// <summary>
/// The model form of an object with many optional fields that repeats in a list. A strict schema makes the model write
/// every field of every entry, so the optional fields move into one list that holds only the fields with a value.
/// </summary>
internal static class SparseToolObject
{
    public const string Field = "set_fields";
    private const string Properties = "properties";
    private const string Required = "required";

    public static void Collect(JsonObject schema)
    {
        if (!schema.Remove(ToolSchemaReferences.Sparse) || schema[Properties] is not JsonObject properties) return;
        var required = schema[Required] as JsonArray ?? [];
        var names = required.Select(name => name!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var entries = new JsonArray();
        foreach (var (name, value) in properties.Where(property => !names.Contains(property.Key)).ToArray())
        {
            properties.Remove(name);
            entries.Add(new JsonObject
            {
                ["type"] = "object",
                [Properties] = new JsonObject { [name] = value },
                [Required] = new JsonArray(name)
            });
        }
        properties[Field] = new JsonObject
        {
            ["type"] = "array",
            ["description"] = "One entry for each field that changes. Leave out every other field. [] changes none.",
            ["items"] = new JsonObject { ["anyOf"] = entries }
        };
        schema[Required] = new JsonArray([.. names.Append(Field).Select(name => JsonValue.Create(name))]);
    }

    /// <summary>Puts the listed fields back on their object. A field that is listed twice keeps its last value.</summary>
    public static JsonElement Expand(JsonElement arguments)
    {
        if (!arguments.GetRawText().Contains(Field, StringComparison.Ordinal)) return arguments.Clone();
        var root = JsonNode.Parse(arguments.GetRawText())!;
        Expand(root);
        return JsonSerializer.SerializeToElement(root);
    }

    private static void Expand(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array) Expand(item);
        if (node is not JsonObject target) return;
        if (target[Field] is JsonArray entries)
        {
            target.Remove(Field);
            foreach (var (name, value) in entries.OfType<JsonObject>().SelectMany(entry => entry).ToArray())
                target[name] = value?.DeepClone();
        }
        foreach (var (_, value) in target) Expand(value);
    }
}
