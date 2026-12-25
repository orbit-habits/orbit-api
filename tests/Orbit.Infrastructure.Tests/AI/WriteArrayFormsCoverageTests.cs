using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Infrastructure.Tests.AI;

/// <summary>Each write tool of the chat registry that holds an array argument has a row in <see cref="WriteArrayForms"/>, so one approval joins its calls.</summary>
public sealed class WriteArrayFormsCoverageTests
{
    private static readonly string[] ArrayFields = ["items", "templates", "positions", "habits", "habit_ids", "tag_ids", "ids", "notification_ids", "suggestion_ids"];

    /// <summary>One call of these tools changes one habit, or already holds many new habits.</summary>
    private static readonly string[] JoinNoOtherCall = ["create_habit", "create_sub_habit", "bulk_create_habits", "update_habit", "move_habit"];

    [Fact]
    public void EveryWriteToolWithAnArrayFormHasARowThatNamesAnArgumentOfItsSchema()
    {
        var missing = new List<string>();
        foreach (var tool in AiInputBudgetTests.RegisteredTools().Where(tool => !tool.IsReadOnly && tool is not IMcpOnlyAiTool && !JoinNoOtherCall.Contains(tool.Name)))
        {
            var properties = JsonSerializer.SerializeToElement(tool.GetParameterSchema()).TryGetProperty("properties", out var found) ? found : default;
            if (properties.ValueKind != JsonValueKind.Object) continue;
            var arrays = ArrayFields.Where(field => properties.TryGetProperty(field, out var property) && property.ToString().Contains("array")).ToArray();
            var form = WriteArrayForms.Of(tool.Name);
            if (arrays.Length > 0 && (form is null || !arrays.Contains(form.Field)))
                missing.Add($"{tool.Name}: {string.Join(",", arrays)}");
        }

        missing.Should().BeEmpty("each write tool with an array argument needs a WriteArrayForms row");
    }

    [Fact]
    public void EveryRowOfTheTableNamesAnArrayArgumentOfItsWriteTool()
    {
        foreach (var tool in AiInputBudgetTests.RegisteredTools())
        {
            if (WriteArrayForms.Of(tool.Name) is not { } form) continue;
            tool.IsReadOnly.Should().BeFalse(tool.Name);
            JsonSerializer.SerializeToElement(tool.GetParameterSchema()).GetProperty("properties").TryGetProperty(form.Field, out _)
                .Should().BeTrue($"{tool.Name} holds {form.Field}");
        }
    }
}
