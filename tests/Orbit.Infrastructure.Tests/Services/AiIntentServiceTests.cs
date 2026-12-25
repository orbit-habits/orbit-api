#pragma warning disable OPENAI001

using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using OpenAI.Responses;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>Each tool declaration reaches the provider with its name, its description and its own schema.</summary>
public class AiIntentServiceTests
{
    [Fact]
    public void AddTools_ADeclaration_KeepsItsSchemaAsWritten()
    {
        var tool = Convert(new
        {
            name = "update_habit",
            description = "Update an existing habit",
            parameters = new
            {
                type = "object",
                properties = new
                {
                    habit_id = new { type = "string", description = "Habit ID" },
                    frequency_unit = new { type = "string", @enum = new[] { "Day", "Week" } },
                    checklist_items = new
                    {
                        type = "array",
                        items = new { type = "object", properties = new { text = new { type = "string" }, is_checked = new { type = "boolean" } } }
                    }
                },
                required = new[] { "habit_id" }
            }
        }).Should().ContainSingle().Subject;

        tool.FunctionName.Should().Be("update_habit");
        tool.FunctionDescription.Should().Be("Update an existing habit");
        tool.StrictModeEnabled.Should().BeFalse("an optional argument stays out of a call");
        using var schema = JsonDocument.Parse(tool.FunctionParameters.ToMemory());
        var properties = schema.RootElement.GetProperty("properties");
        properties.EnumerateObject().Select(property => property.Name).Should().Equal("habit_id", "frequency_unit", "checklist_items");
        properties.GetProperty("frequency_unit").GetProperty("enum").EnumerateArray().Select(value => value.GetString()).Should().Equal("Day", "Week");
        properties.GetProperty("checklist_items").GetProperty("items").GetProperty("properties").GetProperty("is_checked")
            .GetProperty("type").GetString().Should().Be("boolean");
        schema.RootElement.GetProperty("required").EnumerateArray().Single().GetString().Should().Be("habit_id");
    }

    [Fact]
    public void AddTools_ADeclarationWithNoParametersOrDescription_IsAccepted()
    {
        var tool = Convert(new { name = "simple_tool", description = (string?)null }).Should().ContainSingle().Subject;

        tool.FunctionName.Should().Be("simple_tool");
        tool.FunctionDescription.Should().BeNull();
    }

    [Fact]
    public void AddTools_PascalCaseProperties_ReachTheProviderAsCamelCase()
    {
        var tool = Convert(new
        {
            name = "test_tool",
            parameters = new { Type = "object", Properties = new { FirstName = new { type = "string" } } }
        }).Should().ContainSingle().Subject;

        using var schema = JsonDocument.Parse(tool.FunctionParameters.ToMemory());
        schema.RootElement.GetProperty("properties").TryGetProperty("firstName", out _).Should().BeTrue();
    }

    [Fact]
    public void AddTools_ManyDeclarations_HaveOneOrder() =>
        Convert(new { name = "b_tool" }, new { name = "a_tool" }).Select(tool => tool.FunctionName).Should().Equal("a_tool", "b_tool");

    private static FunctionTool[] Convert(params object[] declarations)
    {
        var options = new CreateResponseOptions();
        typeof(AiIntentService).GetMethod("AddTools", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [options, declarations]);
        return [.. options.Tools.Cast<FunctionTool>()];
    }
}
