using System.Text.Json;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>Reads what the loop says to the model about one tool call.</summary>
internal static class ToolOutputReader
{
    internal static JsonElement Json(this AiToolOutput output) => JsonSerializer.Deserialize<JsonElement>(output.Text);

    internal static string? Error(this AiToolOutput output) =>
        Json(output).TryGetProperty("error", out var error) ? error.GetString() : null;

    internal static string? Status(this AiToolOutput output) =>
        Json(output).TryGetProperty("status", out var status) ? status.GetString() : null;
}
