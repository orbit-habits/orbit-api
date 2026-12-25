using System.Text.Json;
using MediatR;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Profile.Commands;

namespace Orbit.Application.Chat.Tools.Implementations;

[ExternalEffectTool]
public class ManageAccountTool(IMediator mediator) : CheckedAiTool, IPreparedIntentTool
{
    public override string Name => "manage_account";
    public override string Description => "Reset the account, request an account deletion code, or confirm account deletion with a code.";

    public override object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            action = new { type = JsonSchemaTypes.String, @enum = new[] { "reset_account", "request_deletion", "confirm_deletion" } },
            code = new { type = new[] { JsonSchemaTypes.String, "null" }, sensitive = true }
        },
        required = new[] { "action" }
    };

    public Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        args = OptionalToolArguments.OmitOptionalNulls(args, GetParameterSchema());
        if (JsonArgumentParser.GetOptionalString(args, "action") is "confirm_deletion" or "reset_account")
            return Task.FromResult<PreparedToolIntent?>(null);
        return ChatToolArgumentCheck.PrepareAsync(this, args,
            () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));
    }

    protected override async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var action = JsonArgumentParser.GetOptionalString(args, "action");
        if (string.IsNullOrWhiteSpace(action))
            return new ToolResult(false, Error: "action is required.");

        return action switch
        {
            "reset_account" => await ChatToolMediator.RunAsync(
                mediator, new ResetAccountCommand(userId), userId, "Account reset completed", new { success = true }, ct, checkOnly),
            "request_deletion" => await ChatToolMediator.RunAsync(
                mediator, new RequestAccountDeletionCommand(userId), userId, "Deletion code requested", new { success = true }, ct, checkOnly),
            "confirm_deletion" => await ConfirmDeletionAsync(args, userId, ct, checkOnly),
            _ => new ToolResult(false, Error: $"Unsupported action '{action}'.")
        };
    }

    private async Task<ToolResult> ConfirmDeletionAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var code = JsonArgumentParser.GetOptionalString(args, "code");
        if (string.IsNullOrWhiteSpace(code))
            return new ToolResult(false, Error: "code is required.");

        var command = new ConfirmAccountDeletionCommand(userId, code);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: userId.ToString(), EntityName: "Account deletion confirmed", Payload: new { scheduledDeletionAt = result.Value })
            : ToolResult.FromFailure(result, userId.ToString());
    }
}
