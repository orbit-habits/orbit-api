using System.Globalization;
using System.Text.Json;
using Orbit.Application.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>One element of an <c>items</c> argument: its habit and the element itself, for the fields of the tool.</summary>
internal readonly record struct HabitItem(Guid HabitId, JsonElement Element);

/// <summary>
/// The one parse of the <c>items</c> argument that many tools share. An item names a habit by <c>habit_id</c> and carries
/// the fields of its own; the tool reads those fields from <see cref="HabitItem.Element"/>. At most
/// <see cref="AppConstants.MaxBulkOperationSize"/> items are accepted, and the single-habit fields may not appear beside it.
/// </summary>
internal static class HabitItemsArgument
{
    public const string Field = "items";

    public static bool Has(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(Field, out _);

    /// <summary>The schema of the <c>items</c> property: an array of at most 100 objects with the given item properties.</summary>
    public static object Schema(IReadOnlyDictionary<string, object> itemProperties, params string[] itemRequired) => new
    {
        type = JsonSchemaTypes.Array,
        description = "Many habits: one entry for each, with no other field beside items.",
        maxItems = AppConstants.MaxBulkOperationSize,
        items = new
        {
            type = JsonSchemaTypes.Object,
            properties = itemProperties,
            required = itemRequired
        }
    };

    public static (IReadOnlyList<HabitItem>? Items, string? Error) Read(JsonElement args, params string[] singleFields) =>
        Read(args, uniqueHabits: false, singleFields);

    /// <summary>
    /// Reads the items. When <paramref name="uniqueHabits"/> is set, a habit that repeats refuses the whole call,
    /// because two items with different values for one habit cannot both apply.
    /// </summary>
    public static (IReadOnlyList<HabitItem>? Items, string? Error) Read(JsonElement args, bool uniqueHabits, params string[] singleFields)
    {
        if (singleFields.Any(field => args.TryGetProperty(field, out _)))
            return (null, $"Send either {string.Join(" and ", singleFields)}, or items, never both.");
        if (!args.TryGetProperty(Field, out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            return (null, "items must be a non-empty array.");
        if (items.GetArrayLength() > AppConstants.MaxBulkOperationSize)
            return (null, $"Send at most {AppConstants.MaxBulkOperationSize} items in one call.");

        var read = new List<HabitItem>();
        var seen = new HashSet<Guid>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !TryGuid(item, "habit_id", out var habitId))
                return (null, "Each item needs a valid habit_id.");
            if (uniqueHabits && !seen.Add(habitId))
                return (null, $"Each habit_id may appear once in items. {habitId} repeats.");
            read.Add(new HabitItem(habitId, item));
        }
        return (read, null);
    }

    public static bool TryGuid(JsonElement element, string field, out Guid id)
    {
        id = Guid.Empty;
        return element.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String
            && Guid.TryParse(value.GetString(), out id) && id != Guid.Empty;
    }

    /// <summary>Reads an optional <c>yyyy-MM-dd</c> field. A missing or null field is <c>null</c> with no error.</summary>
    public static (DateOnly? Date, string? Error) OptionalDate(JsonElement element, string field)
    {
        if (!element.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
            return (null, null);
        return value.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? (date, null) : (null, $"{field} must use the YYYY-MM-DD format.");
    }
}
