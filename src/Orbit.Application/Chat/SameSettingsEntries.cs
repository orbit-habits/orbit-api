using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;

namespace Orbit.Application.Chat;

/// <summary>
/// The short form of a call that creates many habits or many goals. The model writes one complete entry and the other
/// titles that take its settings, and the server writes the other entries, so 80 alike records do not need 80 complete entries.
/// </summary>
public static class SameSettingsEntries
{
    public const string Field = "same_settings";
    private const string Title = "title";
    private const string Titles = "titles";
    private const string EntryTitle = "entry_title";

    /// <summary>The argument that holds the entries of a creation call, or null when the operation has no short form.</summary>
    private static string? EntriesOf(string operationId) => operationId switch
    {
        ToolArgumentNames.BulkCreateHabits => ToolArgumentNames.Habits,
        "create_goal" => ToolArgumentNames.Items,
        _ => null
    };

    internal static object Schema(string operationId) => new
    {
        type = JsonSchemaTypes.Array,
        description = $"Records that differ only in the title: one complete entry in {EntriesOf(operationId)}, and here its title and every other title. "
            + "Each title becomes a record with the settings of that entry. Never shorten the list.",
        items = new
        {
            type = JsonSchemaTypes.Object,
            properties = new
            {
                entry_title = new { type = JsonSchemaTypes.String, description = "The title of the complete entry." },
                titles = new { type = JsonSchemaTypes.Array, maxItems = AppConstants.MaxBulkCreateNodes, items = new { type = JsonSchemaTypes.String } }
            },
            required = new[] { EntryTitle, Titles }
        }
    };

    /// <summary>
    /// Replaces the short form with one entry for each title, after the entry that it copies. A group with no complete
    /// entry of its own leaves the call as the model wrote it, and <see cref="Refusal"/> then answers it.
    /// </summary>
    public static JsonElement Expand(string operationId, JsonElement arguments)
    {
        if (EntriesOf(operationId) is not { } field || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty(Field, out var listed)) return arguments;
        var root = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        root.Remove(Field);
        if (listed.ValueKind != JsonValueKind.Null
            && (listed.ValueKind != JsonValueKind.Array || !listed.EnumerateArray().All(group => Copy(group, root[field] as JsonArray))))
            return arguments;
        return JsonSerializer.SerializeToElement(root);
    }

    /// <summary>The answer to a call that still holds the short form after <see cref="Expand"/>, or null when it holds none.</summary>
    internal static string? Refusal(string operationId, JsonElement arguments) =>
        EntriesOf(operationId) is { } field && arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty(Field, out var listed) && listed.ValueKind != JsonValueKind.Null
            ? $"Nothing was created. Each {EntryTitle} of {Field} needs its complete entry in {field}, with exactly that title. Send the whole call again with that entry."
            : null;

    private static bool Copy(JsonElement group, JsonArray? entries)
    {
        if (entries is null || group.ValueKind != JsonValueKind.Object
            || !group.TryGetProperty(EntryTitle, out var source) || source.ValueKind != JsonValueKind.String
            || !group.TryGetProperty(Titles, out var titles) || titles.ValueKind != JsonValueKind.Array) return false;
        var entry = entries.OfType<JsonObject>().FirstOrDefault(candidate => TitleOf(candidate) == source.GetString());
        if (entry is null) return false;
        var known = entries.OfType<JsonObject>().Select(TitleOf).ToHashSet(StringComparer.Ordinal);
        var position = entries.IndexOf(entry);
        foreach (var title in titles.EnumerateArray().Select(title => title.GetString()).Where(title => known.Add(title)))
        {
            var copy = entry.DeepClone().AsObject();
            copy.Remove(ToolArgumentNames.HabitId);
            copy[Title] = title;
            entries.Insert(++position, copy);
        }
        return true;
    }

    private static string? TitleOf(JsonObject entry) =>
        entry[Title] is JsonValue value && value.TryGetValue<string>(out var title) ? title : null;
}
