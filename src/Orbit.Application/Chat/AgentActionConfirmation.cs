using System.Text.Json;
using Orbit.Application.FeatureFlags;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

/// <summary>
/// The calls that need a stricter confirmation than their capability declares: an operation that the catalog
/// declares stricter than its capability, and these actions of a shared tool. The actions are the two feature-flag
/// actions that change a flag for every account, and the push subscription that routes the notifications of a
/// person to an endpoint that the caller names.
/// </summary>
public static class AgentActionConfirmation
{
    public const string UpdateNotificationsTool = "update_notifications";
    public const string SubscribePushAction = "subscribe_push";

    /// <summary>The stricter of the requirement that the account asks for and the one that the call needs.</summary>
    public static AgentConfirmationRequirement? Escalate(AgentOperation operation, AgentCapability capability,
        JsonElement arguments, AgentConfirmationRequirement? current)
    {
        var needed = IsHeldAction(operation.Id, arguments)
            ? AgentConfirmationRequirement.FreshConfirmation
            : operation.ConfirmationRequirement;
        return needed > (current ?? capability.ConfirmationRequirement) ? needed : current;
    }

    private static bool IsHeldAction(string operationId, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("action", out var action)
            || action.ValueKind != JsonValueKind.String)
            return false;

        var name = action.GetString();
        return operationId switch
        {
            FeatureFlagActions.ToolName => name is FeatureFlagActions.EnableForEveryone or FeatureFlagActions.DisableForEveryone,
            UpdateNotificationsTool => name == SubscribePushAction,
            _ => false
        };
    }
}
