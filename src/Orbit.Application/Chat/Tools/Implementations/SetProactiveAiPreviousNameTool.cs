using MediatR;
using Orbit.Application.Profile.Commands;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools.Implementations;

/// <summary>
/// The previous name of <see cref="SetProactiveAiTool"/>. The model never sees it; it runs an operation that a previous release
/// stored under this name and a call from an MCP client that still uses it, until the contract stage.
/// </summary>
public sealed class SetProactiveAiPreviousNameTool(IMediator mediator) : ToggleProfileSettingTool(mediator), IMcpOnlyAiTool
{
    public override string Name => "set_proactive_astra";
    public override string Description => "Enable or disable proactive push check-ins when the user asks. Requires Pro; in-app proactive items remain available.";
    protected override string SettingLabel => "Proactive check-ins";

    protected override IRequest<Result> CreateCommand(Guid userId, bool enabled) =>
        new SetProactiveAiEnabledCommand(userId, enabled);
}
