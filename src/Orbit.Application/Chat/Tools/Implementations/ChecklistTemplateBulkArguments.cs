using System.Text.Json;
using MediatR;
using Orbit.Application.ChecklistTemplates.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The many-template form of the checklist template tools. The `templates` array holds the objects of the single
/// form, because `items` already holds the checklist item texts of one template.
/// </summary>
internal static class ChecklistTemplateBulkArguments
{
    public const string Key = "templates";

    public static object Schema(object itemSchema) => new
    {
        type = new[] { JsonSchemaTypes.Array, "null" },
        maxItems = AppConstants.MaxBulkOperationSize,
        description = "Many templates in one call, instead of the single arguments. At most 100.",
        items = itemSchema
    };

    public static bool IsBulk(JsonElement args) =>
        args.TryGetProperty(Key, out var value) && value.ValueKind != JsonValueKind.Null;

    public static async Task<ToolResult> RunAsync(IMediator mediator, JsonElement args, Guid userId,
        string[] singleKeys, Func<JsonElement, Guid, (IRequest<Result<BulkTemplateResult>>? Command, string? Error)> build, bool checkOnly,
        CancellationToken ct)
    {
        if (singleKeys.Any(key => args.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null))
            return new ToolResult(false, Error: "Send either templates or the single arguments, not both.");
        if (args.GetProperty(Key).ValueKind != JsonValueKind.Array)
            return new ToolResult(false, Error: "templates must be an array.");

        var count = args.GetProperty(Key).GetArrayLength();
        if (count == 0)
            return Refuse(ValidationErrorCodes.BulkItemsRequired);
        if (count > AppConstants.MaxBulkOperationSize)
            return Refuse(ValidationErrorCodes.BulkTemplateLimit);

        var (command, error) = build(args.GetProperty(Key), userId);
        if (command is null)
            return new ToolResult(false, Error: error);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        return ToToolResult(await mediator.Send(command, ct));
    }

    /// <summary>Refuses an empty or over-limit list whole, with the typed code, before a command is built.</summary>
    private static ToolResult Refuse(string code)
    {
        ErrorCopy.TryResolve(code, isPtBr: false, [], out var message);
        return new ToolResult(false, Error: message, ErrorCode: code);
    }

    public static (IRequest<Result<BulkTemplateResult>>?, string?) BuildCreate(JsonElement array, Guid userId)
    {
        var items = new List<BulkTemplateCreateItem>();
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                return (null, "Each template must be an object with name and items.");
            items.Add(new BulkTemplateCreateItem(JsonArgumentParser.GetOptionalString(element, "name"),
                JsonArgumentParser.ParseStringArray(element, "items")));
        }
        return (new BulkCreateChecklistTemplatesCommand(userId, items), null);
    }

    public static (IRequest<Result<BulkTemplateResult>>?, string?) BuildUpdate(JsonElement array, Guid userId)
    {
        var items = new List<BulkTemplateUpdateItem>();
        foreach (var element in array.EnumerateArray())
        {
            if (!TryReadId(element, out var id))
                return (null, "Each template needs a valid template_id.");
            List<string>? texts = null;
            if (element.TryGetProperty("items", out var list) && list.ValueKind != JsonValueKind.Null)
            {
                if (list.ValueKind != JsonValueKind.Array
                    || list.EnumerateArray().Any(text => text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString())))
                    return (null, "items must contain non-empty checklist item texts.");
                texts = list.EnumerateArray().Select(text => text.GetString()!).ToList();
            }
            items.Add(new BulkTemplateUpdateItem(id, JsonArgumentParser.GetOptionalString(element, "name"), texts));
        }
        return (new BulkUpdateChecklistTemplatesCommand(userId, items), null);
    }

    public static (IRequest<Result<BulkTemplateResult>>?, string?) BuildDelete(JsonElement array, Guid userId)
    {
        var ids = new List<Guid>();
        foreach (var element in array.EnumerateArray())
        {
            if (!TryReadId(element, out var id))
                return (null, "Each template needs a valid template_id.");
            ids.Add(id);
        }
        return (new BulkDeleteChecklistTemplatesCommand(userId, ids), null);
    }

    private static bool TryReadId(JsonElement element, out Guid id)
    {
        id = Guid.Empty;
        return element.ValueKind == JsonValueKind.Object
            && Guid.TryParse(JsonArgumentParser.GetOptionalString(element, "template_id"), out id);
    }

    private static ToolResult ToToolResult(Result<BulkTemplateResult> result)
    {
        if (result.IsFailure)
            return ToolResult.FromFailure(result);
        return result.Value.Results.Any(item => item.Status == BulkTemplateStatus.Success)
            ? new ToolResult(true, Payload: result.Value)
            : new ToolResult(false, Error: result.Value.Results.FirstOrDefault()?.Error ?? "No template changed.",
                Payload: result.Value);
    }
}
