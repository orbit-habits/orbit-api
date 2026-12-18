using System.Text.Json;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Tags.Commands;
using Orbit.Application.Tags.Queries;

namespace Orbit.Application.Chat.Tools.Implementations;

public class ListTagsTool(IMediator mediator) : IAiTool
{
    public string Name => "list_tags";
    public string Description => "List the user's tags with their colors.";
    public bool IsReadOnly => true;

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new { }
    };

    public async Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        var result = await mediator.Send(new GetTagsQuery(userId, BypassCache: true), ct);
        return result.IsSuccess
            ? new ToolResult(true, Payload: result.Value)
            : ToolResult.FromFailure(result);
    }
}

public class CreateTagTool(IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "create_tag";
    public string Description => "Create a new tag with a name and hex color.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            name = new { type = JsonSchemaTypes.String },
            color = new { type = JsonSchemaTypes.String, description = "Hex color code, e.g. #FF5733" },
            items = BulkTagArguments.ItemsSchema(new
            {
                name = new { type = JsonSchemaTypes.String },
                color = new { type = JsonSchemaTypes.String }
            }, ["name", "color"])
        },
        required = Array.Empty<string>()
    };

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (BulkTagArguments.HasItems(args))
        {
            if (BulkTagArguments.MixesSingleArguments(args, "name", "color"))
                return new ToolResult(false, Error: BulkTagArguments.MixedError);
            var (elements, refusal) = BulkTagArguments.Elements(args);
            if (elements is null)
                return refusal!;
            var bulk = new BulkCreateTagsCommand(userId, elements.Select(e => new BulkCreateTagItem(
                JsonArgumentParser.GetOptionalString(e, "name") ?? string.Empty,
                JsonArgumentParser.GetOptionalString(e, "color") ?? string.Empty)).ToList());
            if (checkOnly)
                return await ChatToolArgumentCheck.CheckCommandAsync(mediator, bulk, ct);
            return BulkTagArguments.ToToolResult(await mediator.Send(bulk, ct), "Created");
        }

        var name = JsonArgumentParser.GetOptionalString(args, "name");
        var color = JsonArgumentParser.GetOptionalString(args, "color");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(color))
            return new ToolResult(false, Error: "name and color are required.");

        var command = new CreateTagCommand(userId, name, color);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: result.Value.ToString(), EntityName: name)
            : ToolResult.FromFailure(result);
    }
}

public class UpdateTagTool(IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "update_tag";
    public string Description => "Update a tag's name and color.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            filter = TagNameFilter.Schema("Give every tag whose name starts with this text the same color, with no tag_id, name or items."),
            tag_id = new { type = JsonSchemaTypes.String },
            name = new { type = JsonSchemaTypes.String, description = "New tag name" },
            color = new { type = JsonSchemaTypes.String, description = "New hex color code, e.g. #FF5733" },
            items = BulkTagArguments.ItemsSchema(new
            {
                tag_id = new { type = JsonSchemaTypes.String },
                name = new { type = JsonSchemaTypes.String },
                color = new { type = JsonSchemaTypes.String }
            }, ["tag_id", "name", "color"])
        },
        required = Array.Empty<string>()
    };

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        BulkTagArguments.NamesATag(args)
            ? Task.FromResult(Orbit.Domain.Common.Result.Failure(BulkTagArguments.TagIdError))
            : ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (TagNameFilter.Present(args))
        {
            var expanded = await mediator.Send(new ExpandTagFilterQuery(userId, Name, args), ct);
            if (expanded.IsFailure)
                return ToolResult.FromFailure(expanded);
            args = expanded.Value;
        }
        if (BulkTagArguments.HasItems(args))
        {
            if (BulkTagArguments.MixesSingleArguments(args, "tag_id", "name", "color"))
                return new ToolResult(false, Error: BulkTagArguments.MixedError);
            var (elements, refusal) = BulkTagArguments.Elements(args);
            if (elements is null)
                return refusal!;
            var (ids, idError) = BulkTagArguments.TagIds(elements);
            if (ids is null)
                return new ToolResult(false, Error: idError);
            var bulk = new BulkUpdateTagsCommand(userId, elements.Select((e, i) => new BulkUpdateTagItem(ids[i],
                JsonArgumentParser.GetOptionalString(e, "name") ?? string.Empty,
                JsonArgumentParser.GetOptionalString(e, "color") ?? string.Empty)).ToList());
            if (checkOnly)
                return await ChatToolArgumentCheck.CheckCommandAsync(mediator, bulk, ct);
            return BulkTagArguments.ToToolResult(await mediator.Send(bulk, ct), "Updated");
        }

        var tagIdValue = JsonArgumentParser.GetOptionalString(args, "tag_id");
        if (!Guid.TryParse(tagIdValue, out var tagId))
            return new ToolResult(false, Error: "tag_id is required and must be a valid GUID.");

        var name = JsonArgumentParser.GetOptionalString(args, "name");
        var color = JsonArgumentParser.GetOptionalString(args, "color");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(color))
            return new ToolResult(false, Error: "name and color are required.");

        var command = new UpdateTagCommand(userId, tagId, name, color);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: tagId.ToString(), EntityName: name)
            : ToolResult.FromFailure(result);
    }
}

public class DeleteTagTool(IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "delete_tag";
    public string Description => "Delete a tag. Use only when the user clearly wants a tag removed.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            filter = TagNameFilter.Schema("Delete every tag whose name starts with this text, with no tag_id or items."),
            tag_id = new { type = JsonSchemaTypes.String },
            items = BulkTagArguments.ItemsSchema(new { tag_id = new { type = JsonSchemaTypes.String } }, ["tag_id"])
        },
        required = Array.Empty<string>()
    };

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        BulkTagArguments.NamesATag(args)
            ? Task.FromResult(Orbit.Domain.Common.Result.Failure(BulkTagArguments.TagIdError))
            : ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (TagNameFilter.Present(args))
        {
            var expanded = await mediator.Send(new ExpandTagFilterQuery(userId, Name, args), ct);
            if (expanded.IsFailure)
                return ToolResult.FromFailure(expanded);
            args = expanded.Value;
        }
        if (BulkTagArguments.HasItems(args))
        {
            if (BulkTagArguments.MixesSingleArguments(args, "tag_id"))
                return new ToolResult(false, Error: BulkTagArguments.MixedError);
            var (elements, refusal) = BulkTagArguments.Elements(args);
            if (elements is null)
                return refusal!;
            var (ids, idError) = BulkTagArguments.TagIds(elements);
            if (ids is null)
                return new ToolResult(false, Error: idError);
            var bulk = new BulkDeleteTagsCommand(userId, ids);
            if (checkOnly)
                return await ChatToolArgumentCheck.CheckCommandAsync(mediator, bulk, ct);
            return BulkTagArguments.ToToolResult(await mediator.Send(bulk, ct), "Deleted");
        }

        var tagIdValue = JsonArgumentParser.GetOptionalString(args, "tag_id");
        if (!Guid.TryParse(tagIdValue, out var tagId))
            return new ToolResult(false, Error: "tag_id is required and must be a valid GUID.");

        var command = new DeleteTagCommand(userId, tagId);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: tagId.ToString(), EntityName: "Deleted tag")
            : ToolResult.FromFailure(result);
    }
}

public class RestoreTagsTool(IMediator mediator) : IAiTool, IArgumentCheckTool, ITransactionalAiTool
{
    public string Name => "restore_tags";
    public string Description => "Restore deleted tags in one call, up to 100 tag IDs.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            filter = TagNameFilter.Schema("Restore every deleted tag whose name starts with this text, with no tag_ids."),
            tag_ids = new
            {
                type = JsonSchemaTypes.Array,
                items = new { type = JsonSchemaTypes.String },
                maxItems = AppConstants.MaxBulkOperationSize
            }
        },
        required = Array.Empty<string>()
    };

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (TagNameFilter.Present(args))
        {
            var expanded = await mediator.Send(new ExpandTagFilterQuery(userId, Name, args), ct);
            if (expanded.IsFailure)
                return ToolResult.FromFailure(expanded);
            args = expanded.Value;
        }
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("tag_ids", out var idsElement)
            || idsElement.ValueKind != JsonValueKind.Array)
            return new ToolResult(false, Error: "tag_ids must be an array of tag IDs.");
        var elements = idsElement.EnumerateArray().ToList();
        if (elements.Count == 0)
            return BulkTagArguments.Refuse(ValidationErrorCodes.BulkItemsRequired);
        if (elements.Count > AppConstants.MaxBulkOperationSize)
            return BulkTagArguments.Refuse(ValidationErrorCodes.BulkTagItemsLimit);

        var ids = new List<Guid>();
        foreach (var element in elements)
        {
            if (element.ValueKind != JsonValueKind.String || !Guid.TryParse(element.GetString(), out var id))
                return new ToolResult(false, Error: "tag_ids must contain only valid tag IDs.");
            ids.Add(id);
        }

        var command = new BulkRestoreTagsCommand(userId, ids);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);
        return BulkTagArguments.ToToolResult(await mediator.Send(command, ct), "Restored");
    }
}

internal static class BulkTagArguments
{
    public const string Items = "items";
    public const string TagIdError = "A tag_id is the id that list_tags returns for a tag, never its name. Read the tags with list_tags, then send one call with items that holds every tag.";
    public const string MixedError = "Provide either items or the single-tag arguments, never both.";

    public static bool HasItems(JsonElement args) =>
        args.TryGetProperty(Items, out var items) && items.ValueKind == JsonValueKind.Array;

    /// <summary>A <c>tag_id</c> holds a name in place of the id that <c>list_tags</c> returns.</summary>
    public static bool NamesATag(JsonElement args) =>
        (HasItems(args) ? args.GetProperty(Items).EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object) : [args])
        .Any(item => JsonArgumentParser.GetOptionalString(item, "tag_id") is { } id && !Guid.TryParse(id, out _));

    public static bool MixesSingleArguments(JsonElement args, params string[] singleKeys) =>
        singleKeys.Any(key => args.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null);

    public static object ItemsSchema(object itemProperties, string[] required) => new
    {
        type = JsonSchemaTypes.Array,
        description = "Many tags instead of single arguments.",
        maxItems = Orbit.Application.Common.AppConstants.MaxBulkOperationSize,
        items = new
        {
            type = JsonSchemaTypes.Object,
            properties = itemProperties,
            required
        }
    };

    /// <summary>Refuses an empty or over-limit list whole, with the typed code, before a command is built.</summary>
    public static (List<JsonElement>? Items, ToolResult? Refusal) Elements(JsonElement args)
    {
        var elements = args.GetProperty(Items).EnumerateArray().ToList();
        if (elements.Count == 0)
            return (null, Refuse(ValidationErrorCodes.BulkItemsRequired));
        if (elements.Count > Orbit.Application.Common.AppConstants.MaxBulkOperationSize)
            return (null, Refuse(ValidationErrorCodes.BulkTagItemsLimit));
        return elements.Any(e => e.ValueKind != JsonValueKind.Object)
            ? (null, new ToolResult(false, Error: "Each item must be an object."))
            : (elements, null);
    }

    public static ToolResult Refuse(string code)
    {
        ErrorCopy.TryResolve(code, isPtBr: false, [], out var message);
        return new ToolResult(false, Error: message, ErrorCode: code);
    }

    public static (List<Guid>? Ids, string? Error) TagIds(List<JsonElement> elements)
    {
        var ids = new List<Guid>();
        foreach (var element in elements)
        {
            if (!Guid.TryParse(JsonArgumentParser.GetOptionalString(element, "tag_id"), out var id))
                return (null, "Each item requires a valid tag_id.");
            ids.Add(id);
        }
        return (ids, null);
    }

    public static ToolResult ToToolResult(Orbit.Domain.Common.Result<BulkTagResult> result, string verb)
    {
        if (result.IsFailure)
            return ToolResult.FromFailure(result);
        var applied = result.Value.SucceededCount;
        return new ToolResult(applied > 0, EntityName: $"{verb} {applied} of {result.Value.Results.Count} tags",
            Error: applied > 0 ? null : "No tag was changed.", Payload: result.Value);
    }
}
