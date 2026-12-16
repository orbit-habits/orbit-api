using System.Globalization;
using System.Text.Json;
using MediatR;
using Orbit.Application.ApiKeys.Commands;

namespace Orbit.Application.Chat.Tools.Implementations;

[ExternalEffectTool]
public class ManageApiKeysTool(IMediator mediator) : IPreparedIntentTool
{
    public string Name => "manage_api_keys";
    public string Description => "Create or revoke scoped API keys.";

    public object GetResultSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            key = new { type = JsonSchemaTypes.String, sensitive = true }
        }
    };

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            action = new { type = JsonSchemaTypes.String, @enum = new[] { "create", "revoke" } },
            key_id = new { type = new[] { JsonSchemaTypes.String, "null" } },
            ids = new
            {
                type = new[] { JsonSchemaTypes.Array, "null" },
                items = new { type = JsonSchemaTypes.String },
                maxItems = Orbit.Application.Common.AppConstants.MaxBulkOperationSize,
                description = "For revoke: API key IDs to revoke in one call, instead of key_id. One emailed code covers the whole call."
            },
            name = new { type = new[] { JsonSchemaTypes.String, "null" } },
            scopes = new
            {
                type = new[] { JsonSchemaTypes.Array, "null" },
                items = new { type = JsonSchemaTypes.String, @enum = Orbit.Domain.Models.AgentScopes.All.Order(StringComparer.Ordinal).ToArray() }
            },
            is_read_only = new { type = new[] { JsonSchemaTypes.Boolean, "null" } },
            expires_at_utc = new { type = new[] { JsonSchemaTypes.String, "null" }, description = "ISO-8601 UTC timestamp." }
        },
        required = new[] { "action" }
    };

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    public Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        args = OptionalToolArguments.OmitOptionalNulls(args, GetParameterSchema());
        return ChatToolArgumentCheck.PrepareAsync(this, args,
            () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));
    }

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var action = JsonArgumentParser.GetOptionalString(args, "action");
        if (string.IsNullOrWhiteSpace(action))
            return new ToolResult(false, Error: "action is required.");

        return action switch
        {
            "create" => await CreateAsync(args, userId, ct, checkOnly),
            "revoke" => await RevokeAsync(args, userId, ct, checkOnly),
            _ => new ToolResult(false, Error: $"Unsupported action '{action}'.")
        };
    }

    private async Task<ToolResult> CreateAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var name = JsonArgumentParser.GetOptionalString(args, "name");
        if (string.IsNullOrWhiteSpace(name))
            return new ToolResult(false, Error: "name is required.");

        var scopes = JsonArgumentParser.ParseStringArray(args, "scopes");
        var isReadOnly = JsonArgumentParser.GetOptionalBool(args, "is_read_only") ?? false;
        var expiresAtValue = JsonArgumentParser.GetOptionalString(args, "expires_at_utc");
        DateTime? expiresAtUtc = null;
        if (JsonArgumentParser.PropertyExists(args, "expires_at_utc") &&
            !TryParseUtcTimestamp(expiresAtValue, out expiresAtUtc))
        {
            return new ToolResult(false, Error: "expires_at_utc must be a valid ISO-8601 UTC timestamp.");
        }

        var command = new CreateApiKeyCommand(userId, name, scopes is null ? null : PreparedToolIntent.Values(scopes), isReadOnly, expiresAtUtc);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: result.Value.Id.ToString(), EntityName: result.Value.Name, Payload: result.Value)
            : ToolResult.FromFailure(result, userId.ToString());
    }

    private async Task<ToolResult> RevokeAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HasValue(args, "ids"))
            return await RevokeManyAsync(args, userId, ct, checkOnly);

        var keyId = JsonArgumentParser.GetOptionalString(args, "key_id");
        if (!Guid.TryParse(keyId, out var parsedId))
            return new ToolResult(false, Error: "key_id must be a valid GUID.");

        var command = new RevokeApiKeyCommand(userId, parsedId);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: parsedId.ToString(), EntityName: "Revoked API key", Payload: new { id = parsedId })
            : ToolResult.FromFailure(result, parsedId.ToString());
    }

    private async Task<ToolResult> RevokeManyAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        if (HasValue(args, "key_id"))
            return new ToolResult(false, Error: "Provide key_id or ids, not both.");
        if (args.GetProperty("ids").ValueKind != JsonValueKind.Array)
            return new ToolResult(false, Error: "ids must be an array of API key GUIDs.");

        var rawIds = args.GetProperty("ids").EnumerateArray().Select(item => item.GetString()).ToList();
        if (rawIds.Count == 0)
            return new ToolResult(false, Error: "ids must hold at least one API key id.");
        if (rawIds.Count > Orbit.Application.Common.AppConstants.MaxBulkOperationSize)
            return new ToolResult(false, Error: $"Provide at most {Orbit.Application.Common.AppConstants.MaxBulkOperationSize} ids for each call.");
        if (rawIds.Any(raw => !Guid.TryParse(raw, out _)))
            return new ToolResult(false, Error: "Each id must be a valid GUID.");

        var command = new BulkRevokeApiKeysCommand(userId, rawIds.Select(raw => Guid.Parse(raw!)).ToList());
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        if (result.IsFailure)
            return ToolResult.FromFailure(result);
        var revoked = result.Value.Results.Count(item => item.Status == BulkRevokeStatuses.Success);
        return new ToolResult(revoked > 0, EntityName: $"Revoked {revoked} API keys", Payload: result.Value,
            Error: revoked > 0 ? null : "No API key was revoked.");
    }

    private static bool HasValue(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    private static bool TryParseUtcTimestamp(string? value, out DateTime? parsedUtc)
    {
        parsedUtc = null;

        if (string.IsNullOrWhiteSpace(value))
            return true;

        if (!value.Contains('T') || !DateTime.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
        )
        {
            return false;
        }

        parsedUtc = parsed;
        return true;
    }
}
