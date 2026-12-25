using System.Text.Json;
using System.Text.Json.Nodes;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The loop offers the array tool of each habit change and not the tool for one habit. The scripted and captured models of the
/// tests name the tool for one habit, so this model sends the same change through the array tool. The captured calls also carry
/// the control fields of the old chat, which no tool of the loop has.
/// </summary>
internal sealed class OfferedToolsModel(IAiIntentService inner, AiToolRegistry tools) : IAiIntentService
{
    public async Task<Result<AiResponse>> SendWithToolsAsync(AiToolRequest request, Func<AiStreamEvent, Task>? streamSink = null,
        CancellationToken cancellationToken = default) => Offered(await inner.SendWithToolsAsync(request, streamSink, cancellationToken));

    public async Task<Result<AiResponse>> ContinueAsync(AiConversationContext context, IReadOnlyList<AiToolOutput> outputs, string? note = null,
        bool answerNow = false, Func<AiStreamEvent, Task>? streamSink = null, CancellationToken cancellationToken = default) =>
        Offered(await inner.ContinueAsync(context, outputs, note, answerNow, streamSink, cancellationToken));

    private Result<AiResponse> Offered(Result<AiResponse> response) => response is null || response.IsFailure || response.Value.ToolCalls is not { } calls
        ? response! : Result.Success(response.Value with { ToolCalls = [.. calls.Select(Offered)] });

    private static readonly string[] OldControlFields = ["orbit_write_complete", "orbit_read_complete", "request_actions"];

    private AiToolCall Offered(AiToolCall call)
    {
        if (call.Args.ValueKind == JsonValueKind.Object && OldControlFields.Any(field => call.Args.TryGetProperty(field, out _)))
        {
            var item = JsonNode.Parse(call.Args.GetRawText())!.AsObject();
            foreach (var field in OldControlFields) item.Remove(field);
            call = call with { Args = JsonSerializer.SerializeToElement(item) };
        }
        var (name, arguments) = call.Name switch
        {
            "create_habit" or "create_sub_habit" => ("bulk_create_habits", (Func<JsonObject, JsonObject>)(item => new JsonObject { ["habits"] = new JsonArray(item) })),
            "log_habit" => ("bulk_log_habits", ForIds),
            "skip_habit" => ("bulk_skip_habits", ForIds),
            "delete_habit" => ("bulk_delete_habits", ForIds),
            _ => (call.Name, item => item)
        };
        if (name == call.Name || call.Args.ValueKind != JsonValueKind.Object || tools.GetTool(name) is null) return call;
        return call with { Name = name, Args = JsonSerializer.SerializeToElement(arguments(JsonNode.Parse(call.Args.GetRawText())!.AsObject())) };
    }

    private static JsonObject ForIds(JsonObject item)
    {
        var id = item["habit_id"]?.DeepClone();
        item.Remove("habit_id");
        item["habit_ids"] = new JsonArray(id);
        return item;
    }
}
