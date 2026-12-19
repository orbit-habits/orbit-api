using System.Text.Json;
using System.Text.Json.Nodes;
using MediatR;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The name filter of the tag write tools. The server selects the tags, so a call for many tags holds no id that the model copies.
/// The expansion gives the list form of the same call. A preview stores that list, so an approval changes exactly the tags it showed.
/// </summary>
internal static class TagNameFilter
{
    private const string NameStart = "name_prefix";
    private const string DeleteTag = "delete_tag";
    private const string UpdateTag = "update_tag";
    private const string RestoreTags = "restore_tags";
    private const string TagIds = "tag_ids";
    private const string TagId = "tag_id";
    private const string Color = "color";

    public static bool Applies(string operationId, JsonElement arguments) =>
        operationId is DeleteTag or UpdateTag or RestoreTags && Present(arguments);

    public static bool Present(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(NameStart, out var nameStart)
        && nameStart.ValueKind != JsonValueKind.Null;

    /// <summary>Gives a tag write the list form of its call before the tool reads the arguments.</summary>
    public static async Task<ToolResult> RunAsync(IMediator mediator, ExpandTagFilterQuery call,
        Func<JsonElement, Task<ToolResult>> write, CancellationToken ct)
    {
        if (!Present(call.Arguments))
            return await write(call.Arguments);
        var expanded = await mediator.Send(call, ct);
        return expanded.IsFailure ? ToolResult.FromFailure(expanded) : await write(expanded.Value);
    }

    /// <summary>A restore selects among the deleted tags, and every other write among the live ones.</summary>
    public static async Task<Result<JsonElement>> ExpandAsync(string operationId, JsonElement arguments,
        IGenericRepository<Tag> tagRepository, Guid userId, CancellationToken ct)
    {
        var expanded = JsonNode.Parse(arguments.GetRawText())!.AsObject();
        if (expanded[NameStart] is not JsonValue value || !value.TryGetValue<string>(out var nameStart)
            || string.IsNullOrWhiteSpace(nameStart))
            return Result.Failure<JsonElement>("name_prefix must be a text.");
        string[] replaced = operationId switch
        {
            DeleteTag => [TagId, BulkTagArguments.Items],
            UpdateTag => [TagId, "name", BulkTagArguments.Items],
            _ => [TagIds]
        };
        if (replaced.Any(name => expanded[name] is not null))
            return Result.Failure<JsonElement>($"Provide name_prefix without {string.Join(", ", replaced)}.");
        var color = expanded[Color] is JsonValue colorValue && colorValue.TryGetValue<string>(out var text) ? text : null;
        if (operationId == UpdateTag && string.IsNullOrWhiteSpace(color))
            return Result.Failure<JsonElement>("color is required with name_prefix.");

        var owned = operationId == RestoreTags
            ? await tagRepository.FindIgnoringFiltersAsync(tag => tag.UserId == userId && tag.IsDeleted, cancellationToken: ct)
            : await tagRepository.FindAsync(tag => tag.UserId == userId, ct);
        var matches = owned.Where(tag => tag.Name.StartsWith(nameStart.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(tag => tag.Name, StringComparer.Ordinal).ThenBy(tag => tag.Id).ToList();
        if (matches.Count == 0)
            return Result.Failure<JsonElement>(ErrorMessages.TagNotFound);
        if (matches.Count > AppConstants.MaxBulkOperationSize)
        {
            var refusal = BulkTagArguments.Refuse(ValidationErrorCodes.BulkTagItemsLimit);
            return Result.Failure<JsonElement>(refusal.Error!, refusal.ErrorCode!);
        }

        foreach (var name in replaced.Append(NameStart).Append(Color))
            expanded.Remove(name);
        if (operationId == RestoreTags)
            expanded[TagIds] = new JsonArray([.. matches.Select(tag => (JsonNode)tag.Id.ToString())]);
        else
            expanded[BulkTagArguments.Items] = new JsonArray([.. matches.Select(tag =>
            {
                var item = new JsonObject { [TagId] = tag.Id.ToString() };
                if (operationId == UpdateTag)
                {
                    item["name"] = tag.Name;
                    item[Color] = color;
                }
                return (JsonNode)item;
            })]);
        return Result.Success(JsonSerializer.SerializeToElement(expanded));
    }
}

public record ExpandTagFilterQuery(Guid UserId, string OperationId, JsonElement Arguments) : IRequest<Result<JsonElement>>;

public class ExpandTagFilterQueryHandler(IGenericRepository<Tag> tagRepository)
    : IRequestHandler<ExpandTagFilterQuery, Result<JsonElement>>
{
    public Task<Result<JsonElement>> Handle(ExpandTagFilterQuery request, CancellationToken cancellationToken) =>
        TagNameFilter.ExpandAsync(request.OperationId, request.Arguments, tagRepository, request.UserId, cancellationToken);
}
