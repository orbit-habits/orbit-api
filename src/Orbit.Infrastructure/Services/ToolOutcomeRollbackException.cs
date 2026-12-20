using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Services;

public sealed class ToolOutcomeRollbackException(ToolResult result)
    : Exception("Transactional tool returned a failed outcome.")
{
    public ToolResult Result { get; } = result;
}
