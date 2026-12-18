using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Tools.Implementations;

namespace Orbit.Application.Tests.Chat.Tools;

public class BulkTagToolsTests
{
    private static readonly Orbit.Application.Chat.Tools.IAiTool[] Tools =
    [
        new CreateTagTool(null!), new UpdateTagTool(null!), new DeleteTagTool(null!)
    ];

    [Fact]
    public void EachTagWriteTool_ListsItemsWithMaxItems100()
    {
        foreach (var tool in Tools)
        {
            var schema = JsonSerializer.SerializeToElement(tool.GetParameterSchema());
            var items = schema.GetProperty("properties").GetProperty("items");
            items.GetProperty("maxItems").GetInt32().Should().Be(100, tool.Name);
            items.GetProperty("type").GetString().Should().Be("array", tool.Name);
        }
    }

    [Theory]
    [InlineData("create_tag", """{"name":"A","items":[{"name":"B","color":"#112233"}]}""")]
    [InlineData("update_tag", """{"tag_id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301","items":[]}""")]
    [InlineData("delete_tag", """{"tag_id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301","items":[{"tag_id":"3f2504e0-4f89-11d3-9a0c-0305e82c3301"}]}""")]
    public async Task ASingleArgumentWithItems_IsRefusedBeforeAnyWrite(string name, string json)
    {
        var tool = Tools.Single(t => t.Name == name);
        using var document = JsonDocument.Parse(json);

        var result = await tool.ExecuteAsync(document.RootElement, Guid.NewGuid(), default);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("never both");
    }
}
