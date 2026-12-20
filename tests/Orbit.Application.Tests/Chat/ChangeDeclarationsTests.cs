using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// Each change kind reaches the model with the rule to send a change call for each action that it declares (class
/// <c>assistant-change-list-held-nothing</c>, thomasluizon/orbit-tickets#2911).
/// </summary>
public sealed class ChangeDeclarationsTests
{
    private const string OneCallForEachActionRule =
        "Send in this response a change call for each listed action: delete and edit need a delete call and an edit call here, never one now and one later.";

    private static readonly IAiTool[] ChangeTools = [.. typeof(IAiTool).Assembly.GetTypes()
        .Where(type => type.IsClass && !type.IsAbstract && typeof(IAiTool).IsAssignableFrom(type))
        .Select(type => (IAiTool)RuntimeHelpers.GetUninitializedObject(type))
        .Where(ChangeKinds.IsKind)];

    [Fact]
    public void EachChangeKind_TellsTheModelToSendACallForEachDeclaredAction()
    {
        ChangeTools.Select(tool => tool.Name).Should().Contain(["bulk_create_habits", "bulk_delete_habits", "update_habit"]);

        var without = ChangeTools.Where(tool => !ActionsDescription(tool).Contains(OneCallForEachActionRule, StringComparison.Ordinal))
            .Select(tool => tool.Name);

        without.Should().BeEmpty();
    }

    private static string ActionsDescription(IAiTool tool)
    {
        var schema = (JsonObject)ChangeDeclarations.WithListArguments(tool.Name, tool.GetParameterSchema());
        return schema["properties"]![ChangeDeclarations.ActionsArgument]!["description"]!.GetValue<string>();
    }
}
