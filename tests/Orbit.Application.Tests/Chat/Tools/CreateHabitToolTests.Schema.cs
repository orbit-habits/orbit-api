using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Common;
using NSubstitute;
using Orbit.Domain.Interfaces;
using FluentAssertions;

namespace Orbit.Application.Tests.Chat.Tools;

public partial class CreateHabitToolTests
{
    private static JsonNode WithoutDescriptions(JsonNode node)
    {
        var schema = node.AsObject();
        schema.Remove("description");
        if (schema["properties"] is JsonObject properties)
            foreach (var field in properties)
                WithoutDescriptions(field.Value!);
        if (schema["items"] is JsonObject items)
            WithoutDescriptions(items);
        if (schema["anyOf"] is JsonArray alternatives)
            foreach (var alternative in alternatives)
                WithoutDescriptions(alternative!);
        return node;
    }
}
