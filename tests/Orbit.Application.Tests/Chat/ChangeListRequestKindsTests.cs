using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// The model counts the kinds of change of the request before it writes the first change, and a list with fewer kinds is
/// sent back once (thomasluizon/orbit-tickets#2225).
/// </summary>
public sealed class ChangeListRequestKindsTests
{
    private static ProposedChange Change(string id, string kind) => new(id, kind, JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public void ADeleteWithNoRenameIsSentBackWhenTheRequestNeedsTwoKinds()
    {
        var error = ChangeListCompiler.MissingKinds(2, [Change("c0", "bulk_delete_habits")], []);

        error.Should().NotBeNull();
        error!.Change.Should().Be("c0");
        error.Code.Should().Be(ChangeListCompiler.KindMissing);
        error.Message.Should().Contain("needs 2 kinds").And.Contain("holds 1");
    }

    [Theory]
    [InlineData(2, "bulk_delete_habits", "bulk_update_habits")]
    [InlineData(1, "bulk_delete_habits", "bulk_delete_habits")]
    [InlineData(0, "bulk_delete_habits", "bulk_delete_habits")]
    [InlineData(2, "delete_habit", "bulk_update_habits")]
    public void AListThatHoldsTheCountedKindsIsNotSentBack(int asked, string first, string second)
    {
        ChangeListCompiler.MissingKinds(asked, [Change("c0", first), Change("c1", second)], []).Should().BeNull();
    }

    [Fact]
    public void AKindOfAnEarlierPreviewOfTheTurnCounts()
    {
        ChangeListCompiler.MissingKinds(2, [Change("c0", "bulk_update_habits")], ["bulk_delete_habits"]).Should().BeNull();
    }

    [Fact]
    public void AnEmptyListIsNeverSentBack()
    {
        ChangeListCompiler.MissingKinds(3, [], []).Should().BeNull();
    }

    [Fact]
    public void TheCountIsReadFromTheCallsAndLeftOutOfTheChange()
    {
        var call = new AiToolCall("bulk_delete_habits", "c0",
            JsonSerializer.SerializeToElement(new { request_kinds = 2, plan_title = "Water", habit_ids = new[] { "a" } }));

        ChangeDeclarations.RequestKinds([call, call with { Id = "c1", Args = JsonSerializer.SerializeToElement(new { request_kinds = 1 }) }]).Should().Be(2);
        ChangeDeclarations.RequestKinds([new AiToolCall("bulk_delete_habits", "c2", JsonSerializer.SerializeToElement(new { }))]).Should().Be(0);
        var change = ChangeDeclarations.Read(call).Single();
        change.Arguments.TryGetProperty("request_kinds", out _).Should().BeFalse();
        change.Arguments.TryGetProperty("plan_title", out _).Should().BeFalse();
        change.Arguments.TryGetProperty("habit_ids", out _).Should().BeTrue();
    }

    [Fact]
    public void TheSchemaOfEachKindHoldsTheCountFirst()
    {
        var schema = (JsonObject)ChangeDeclarations.WithPlanTitle(new
        {
            type = "object",
            properties = new { habit_ids = new { type = "array" }, orbit_write_complete = new { type = "boolean" } }
        });

        var names = schema["properties"]!.AsObject().Select(property => property.Key).ToArray();
        names.Should().Contain(ChangeDeclarations.RequestKindsArgument);
        names.First().Should().Be(ChangeDeclarations.RequestKindsArgument);
        schema["properties"]![ChangeDeclarations.RequestKindsArgument]!["type"]!.GetValue<string>().Should().Be("integer");
    }
}
