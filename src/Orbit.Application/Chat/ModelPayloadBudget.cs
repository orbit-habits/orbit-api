using System.Text.Json;
using System.Text.Json.Serialization;
using Orbit.Application.Common;

namespace Orbit.Application.Chat;

internal static class ModelPayloadBudget
{
    private const int MaxNameLength = 64;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static bool Fits(object payload, int reservedCharacters = 0) =>
        JsonSerializer.Serialize(payload, SerializerOptions).Length <= AppConstants.MaxAiToolPayloadJsonLength - reservedCharacters;

    public static string ShortName(string name)
    {
        if (name.Length <= MaxNameLength) return name;
        return name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)];
    }
}
