using Orbit.Application.FeatureFlags;
using System.Globalization;
using System.Text.Json;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Services;

public partial class AgentCatalogService : IAgentCatalogService
{
    private readonly IReadOnlyList<AgentCapability> _capabilities;
    private readonly Lazy<IReadOnlyList<AgentOperation>> _operations;
    private readonly IReadOnlyList<AppSurface> _surfaces;
    private readonly IReadOnlyList<UserDataCatalogEntry> _userDataCatalog;
    private readonly Dictionary<string, AgentCapability> _capabilitiesById;
    private readonly Lazy<Dictionary<string, AgentOperation>> _operationsById;
    private readonly Dictionary<string, AgentCapability> _capabilitiesByChatTool;
    private readonly Dictionary<string, AgentCapability> _capabilitiesByMcpTool;

    public AgentCatalogService(IEnumerable<IAiTool>? tools = null)
    {
        _capabilities = BuildCapabilities();
        _capabilitiesById = _capabilities.ToDictionary(capability => capability.Id, StringComparer.OrdinalIgnoreCase);
        _capabilitiesByChatTool = _capabilities
            .SelectMany(capability => (capability.ChatToolNames ?? []).Select(toolName => (toolName, capability)))
            .ToDictionary(item => item.toolName, item => item.capability, StringComparer.OrdinalIgnoreCase);
        _capabilitiesByMcpTool = _capabilities
            .SelectMany(capability => (capability.McpToolNames ?? []).Select(toolName => (toolName, capability)))
            .ToDictionary(item => item.toolName, item => item.capability, StringComparer.OrdinalIgnoreCase);
        var catalogTools = tools?.ToArray() ?? [];
        _operations = new(() => BuildOperations(catalogTools));
        _operationsById = new(() => _operations.Value.ToDictionary(operation => operation.Id, StringComparer.OrdinalIgnoreCase));
        _surfaces = BuildSurfaces();
        _userDataCatalog = BuildUserDataCatalog();
    }

    public IReadOnlyList<AgentCapability> GetCapabilities() => _capabilities.Where(capability => capability.Domain != AdminDomain).ToList();

    public IReadOnlyList<AgentOperation> GetOperations() => _operations.Value.Where(operation => operation.Id != FeatureFlagActions.ToolName).ToList();

    public IReadOnlyList<AppSurface> GetSurfaces() => _surfaces;

    public IReadOnlyList<UserDataCatalogEntry> GetUserDataCatalog() => _userDataCatalog;

    public AgentCapability? GetCapability(string capabilityId)
        => _capabilitiesById.GetValueOrDefault(capabilityId);

    public AgentOperation? GetOperation(string operationId)
        => _operationsById.Value.GetValueOrDefault(operationId);

    public AgentCapability? GetCapabilityByChatTool(string toolName)
        => _capabilitiesByChatTool.GetValueOrDefault(toolName);

    public AgentCapability? GetCapabilityByMcpTool(string toolName)
        => _capabilitiesByMcpTool.GetValueOrDefault(toolName);

    private static JsonElement CloneJson(object value)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value));
        return document.RootElement.Clone();
    }

    private static string ToDisplayName(string name)
    {
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.Replace('_', ' '));
    }
}
