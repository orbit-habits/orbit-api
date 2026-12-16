using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>Each write tool of the chat registry that holds an array argument has a row in <see cref="WriteArrayForms"/>, so the merge and the guard know it.</summary>
public sealed class WriteArrayFormsCoverageTests
{
    private static readonly string[] ArrayFields = ["items", "templates", "positions", "habits", "habit_ids", "tag_ids", "ids", "notification_ids", "suggestion_ids"];

    [Fact]
    public void EveryWriteToolWithAnArrayFormHasARowThatNamesAnArgumentOfItsSchema()
    {
        var missing = new List<string>();
        foreach (var tool in new AiToolRegistry(StrictChatToolSchemaTests.AllTools()).GetAll().Where(tool => !tool.IsReadOnly && tool is not IMcpOnlyAiTool))
        {
            var properties = JsonSerializer.SerializeToElement(tool.GetParameterSchema()).TryGetProperty("properties", out var found) ? found : default;
            if (properties.ValueKind != JsonValueKind.Object) continue;
            var arrays = ArrayFields.Where(field => properties.TryGetProperty(field, out var property) && property.ToString().Contains("array")).ToArray();
            var form = WriteArrayForms.Of(tool.Name);
            if (arrays.Length > 0 && (form is null || form.Target == tool.Name && !arrays.Contains(form.Field)))
                missing.Add($"{tool.Name}: {string.Join(",", arrays)}");
        }

        missing.Should().BeEmpty("each write tool with an array argument needs a WriteArrayForms row");
    }

    [Fact]
    public void EveryRowOfTheTableNamesAWriteToolWithItsArrayArgument()
    {
        var registry = new AiToolRegistry(StrictChatToolSchemaTests.AllTools());
        foreach (var name in WriteArrayForms.Tools)
        {
            var form = WriteArrayForms.Of(name)!;
            registry.GetTool(name).Should().NotBeNull(name);
            var target = registry.GetTool(form.Target);
            target.Should().NotBeNull(form.Target);
            target!.IsReadOnly.Should().BeFalse(form.Target);
            JsonSerializer.SerializeToElement(target.GetParameterSchema()).GetProperty("properties").TryGetProperty(form.Field, out _)
                .Should().BeTrue($"{form.Target} holds {form.Field}");
        }
    }
}
