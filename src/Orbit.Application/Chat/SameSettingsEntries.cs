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

    /// <summary>Replaces the short form with one entry for each title, after the entry that it copies.</summary>
    public static JsonElement Expand(string operationId, JsonElement arguments)
    {
        if (EntriesOf(operationId) is not { } field || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty(Field, out var listed)) return arguments;
        var root = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        root.Remove(Field);
        if (listed.ValueKind == JsonValueKind.Array && root[field] is JsonArray entries)
            foreach (var group in listed.EnumerateArray())
                Copy(group, entries);
        return JsonSerializer.SerializeToElement(root);
    }

    private static void Copy(JsonElement group, JsonArray entries)
    {
        var entry = entries.OfType<JsonObject>().FirstOrDefault(candidate => TitleOf(candidate) == group.GetProperty(EntryTitle).GetString())
            ?? entries.OfType<JsonObject>().LastOrDefault();
        if (entry is null) return;
        var known = entries.OfType<JsonObject>().Select(TitleOf).ToHashSet(StringComparer.Ordinal);
        var position = entries.IndexOf(entry);
        foreach (var title in group.GetProperty(Titles).EnumerateArray().Select(title => title.GetString()).Where(title => known.Add(title)))
        {
            var copy = entry.DeepClone().AsObject();
            copy.Remove(ToolArgumentNames.HabitId);
            copy[Title] = title;
            entries.Insert(++position, copy);
        }
    }

    private static string? TitleOf(JsonObject entry) =>
        entry[Title] is JsonValue value && value.TryGetValue<string>(out var title) ? title : null;
}
