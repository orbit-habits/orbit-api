using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Tools;

namespace Orbit.Application.Tests.Chat;

public class AiToolRegistryTests
{
    [Fact]
    public void GetTool_FindsByName_CaseInsensitive()
    {
        var tools = new IAiTool[] { new FakeTool("log_habit") };
        var registry = new AiToolRegistry(tools);

        registry.GetTool("LOG_HABIT").Should().NotBeNull();
        registry.GetTool("log_habit").Should().NotBeNull();
    }

    private class FakeTool(string name, bool isReadOnly = false) : IAiTool
    {
        public string Name => name;
        public string Description => $"Fake tool: {name}";
        public bool IsReadOnly => isReadOnly;
        public object GetParameterSchema() => new { type = "OBJECT" };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
            => Task.FromResult(new ToolResult(true));
    }
}
