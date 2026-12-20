using System.Text.Json;
using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Support.Commands;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat.Tools.Implementations;

[ExternalEffectTool]
public class SendSupportRequestTool(IMediator mediator, IDistributedRateLimitService limiter)
    : IAiTool, IArgumentCheckTool, IProviderCallTool
{
    public string Name => "send_support_request";
    public string Description => "Send a support request on behalf of the user.";

    public object GetParameterSchema() => new
    {
        type = JsonSchemaTypes.Object,
        properties = new
        {
            subject = new { type = JsonSchemaTypes.String },
            message = new { type = JsonSchemaTypes.String }
        },
        required = new[] { "subject", "message" }
    };

    /// <summary>
    /// Every call sends an email, so it runs in no transaction of the caller. The limiter commits the permit in its
    /// own transaction, and it cannot open one inside another.
    /// </summary>
    public bool CallsProvider(JsonElement arguments) => true;

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Orbit.Domain.Common.Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    private async Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly)
    {
        var subject = JsonArgumentParser.GetOptionalString(args, "subject");
        var message = JsonArgumentParser.GetOptionalString(args, "message");

        if (string.IsNullOrWhiteSpace(subject) ||
            string.IsNullOrWhiteSpace(message))
        {
            return new ToolResult(false, Error: "subject and message are required.");
        }

        var command = new SendSupportCommand(userId, "", "", subject, message);
        if (checkOnly)
            return await ChatToolArgumentCheck.CheckCommandAsync(mediator, command, ct);

        if (!await TryAcquireAsync(userId, ct))
            return ToolResult.FromFailure(Orbit.Domain.Common.Result.Failure(ErrorMessages.TooManyRequests), userId.ToString());

        var result = await mediator.Send(command, ct);
        return result.IsSuccess
            ? new ToolResult(true, EntityId: userId.ToString(), EntityName: "Support request sent", Payload: new { subject })
            : ToolResult.FromFailure(result, userId.ToString());
    }

    /// <summary>
    /// Takes the same per-account <c>support</c> permit as the HTTP route, so chat and MCP share its limit.
    /// The limiter fails open, like the route filter does for this policy.
    /// </summary>
    private async Task<bool> TryAcquireAsync(Guid userId, CancellationToken ct)
    {
        try
        {
            return (await limiter.TryAcquireAsync(SupportRateLimitPolicy, $"user:{userId}", ct)).Allowed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return true;
        }
    }

    private const string SupportRateLimitPolicy = "support";
}
