using System.Text.Json;
using MediatR;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools;

internal static class ChatToolArgumentCheck
{
    public static async Task<Result> CheckAsync(IAiTool tool, JsonElement args, Func<Task<ToolResult>> prepare)
    {
        var parameterSchema = tool.GetParameterSchema();
        args = OptionalToolArguments.OmitOptionalNulls(args, parameterSchema);
        if (!HasValidShape(tool, args))
            return Result.Failure(InvalidShapeMessage(tool, args));
        var result = await prepare();
        return result.Success ? Result.Success()
            : result.ErrorCode is { } code ? Result.Failure(result.Error!, code) : Result.Failure(result.Error!);
    }

    private const string WrongMarker = "Wrong: ";

    /// <summary>The first leaf path that an invalid-arguments message names, or an empty text.</summary>
    internal static string FirstWrongPath(string message)
    {
        var start = message.IndexOf(WrongMarker, StringComparison.Ordinal);
        return start < 0 ? string.Empty : message[(start + WrongMarker.Length)..].Split(' ')[0].TrimEnd('.', ';');
    }

    private static string InvalidShapeMessage(IAiTool tool, JsonElement args)
    {
        var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());
        var wrong = args.ValueKind != JsonValueKind.Object ? [] : ProactiveProposal.StripMetadata(args).EnumerateObject()
            .Where(field => field.Name != "preview_item_id"
                && (!AgentArgumentSchema.Accepts(schema, field.Name, field.Value) || !PreservesListEntries(field.Name, field.Value)))
            .SelectMany(field => schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty(field.Name, out var declared)
                ? WrongLeaves(schema, declared, field.Name, field.Value, field.Name).DefaultIfEmpty(field.Name) : [field.Name])
            .ToArray();
        var named = wrong.Length == 0 ? string.Empty : $" {WrongMarker}{string.Join("; ", wrong)}.";
        return $"Invalid tool arguments. Send each field with the name and type of the tool schema.{named}";
    }

    private static IEnumerable<string> WrongLeaves(JsonElement root, JsonElement schema, string field, JsonElement value, string path)
    {
        schema = ToolSchemaReferences.Resolve(schema, root);
        if (value.ValueKind == JsonValueKind.Object && schema.TryGetProperty("properties", out var properties))
            return value.EnumerateObject().SelectMany(property => properties.TryGetProperty(property.Name, out var child)
                ? WrongLeaves(root, child, property.Name, property.Value, $"{path}.{property.Name}") : [$"{path}.{property.Name}"]);
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
            return value.EnumerateArray().SelectMany((entry, index) => WrongLeaves(root, items, field, entry, $"{path}[{index}]"));
        var holder = JsonSerializer.SerializeToElement(new { properties = new Dictionary<string, JsonElement> { [field] = schema } });
        if (AgentArgumentSchema.Accepts(holder, field, value) && PreservesListEntries(field, value))
            return [];
        var form = schema.TryGetProperty("enum", out var options) ? string.Join(", ", options.EnumerateArray().Select(option => option.ToString()))
            : AgentArgumentSchema.IsTimeField(field) ? "HH:mm"
            : AgentArgumentSchema.IsDateField(field) ? "yyyy-MM-dd" : "the type of the schema";
        return [$"{path} takes {form}"];
    }

    internal static bool HasValidShape(IAiTool tool, JsonElement args)
    {
        args = ProactiveProposal.StripMetadata(args);
        var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());
        return args.ValueKind == JsonValueKind.Object
            && args.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count()
                == args.EnumerateObject().Count()
            && !args.EnumerateObject().Any(field => field.Name != "preview_item_id"
                && (!AgentArgumentSchema.Accepts(schema, field.Name, field.Value)
                    || !PreservesListEntries(field.Name, field.Value)));
    }

    internal static async Task<PreparedToolIntent?> PrepareAsync(IAiTool tool, JsonElement args,
        Func<Task<ToolResult>> prepare)
    {
        if (!HasValidShape(tool, args))
            return null;
        var result = await prepare();
        return result is { Success: true, Payload: CommandIntent intent }
            ? PreparedToolIntent.Create(intent, args) : null;
    }

    internal sealed record CommandIntent(object Command);

    internal static ToolResult PreparedCommands(IEnumerable<object> commands) =>
        new(true, Payload: new CommandIntent(PreparedToolIntent.Values(commands)));

    private static bool PreservesListEntries(string field, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            return value.EnumerateObject().All(property => PreservesListEntries(property.Name, property.Value));
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().All(item => item.ValueKind != JsonValueKind.String
                ? PreservesListEntries(field, item) : !string.IsNullOrWhiteSpace(item.GetString()));
        if (field is "text" or "title" or "unit" && value.ValueKind == JsonValueKind.String)
            return !string.IsNullOrWhiteSpace(value.GetString());
        return true;
    }

    public static async Task<ToolResult> CheckCommandAsync(IMediator mediator, object command, CancellationToken ct)
    {
        var result = await mediator.Send(new CheckChatCommandQuery(command), ct);
        return result.IsSuccess ? new ToolResult(true, Payload: new CommandIntent(command)) : ToolResult.FromFailure(result);
    }
}
