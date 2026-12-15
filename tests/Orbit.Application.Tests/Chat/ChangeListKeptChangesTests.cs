using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The next list of a turn also holds the changes of a refused list that had no error (thomasluizon/orbit-tickets#2782).
/// In 11 failed attempts on staging the model sent one kind of change, read the error and sent only the other kind, so the
/// person got half of the request or nothing.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse Declaring(AiResponse response, params string[] actions) => response with
    {
        ToolCalls = [.. response.ToolCalls!.Select(call =>
        {
            var args = JsonNode.Parse(call.Args.GetRawText())!.AsObject();
            args[ChangeDeclarations.ActionsArgument] = JsonSerializer.SerializeToNode(actions);
            return call with { Args = JsonSerializer.SerializeToElement(args) };
        })]
    };

    private static AiResponse DeleteOnly(Habit[] children, params string[] actions) => Declaring(Split(children[4..], []), actions);

    private static AiResponse RenameOnly(Habit[] children, params string[] actions) => Declaring(Split([], children[..4]), actions);

    [Theory]
    [InlineData("en", true, new[] { "edit" })]
    [InlineData("pt-BR", true, new[] { "delete", "edit" })]
    [InlineData("en", false, new[] { "edit" })]
    [InlineData("pt-BR", false, new[] { "delete", "edit" })]
    public async Task ChangeListKept_TheMissingKindAloneCompletesTheRefusedList(string language, bool deleteFirst, string[] declared)
    {
        var run = await RunChangeListAsync(language,
            children => deleteFirst ? DeleteOnly(children, "delete", "edit") : RenameOnly(children, "delete", "edit"),
            children => [deleteFirst ? RenameOnly(children, declared) : DeleteOnly(children, declared), Text(language)]);

        run.ToolResults[0].SelectMany(ErrorsOf).Should().ContainSingle().Which.Code.Should().Be(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
        (await run.Store.GetAwaitingAsync(UserId)).Should().ContainSingle("the refused list left no preview");
    }

    [Fact]
    public async Task ChangeListKept_TheMissingKindAfterTheSplitCheckCompletesTheList()
    {
        var run = await RunChangeListAsync("en", children => DeleteOnly(children, "delete"),
            children => [RenameOnly(children, "edit"), Text("en")]);

        run.ToolResults[0].SelectMany(ErrorsOf).Should().ContainSingle().Which.Code.Should().Be(ChangeListCompiler.CheckSplit);
        ShouldHoldTheWholeSplit(run);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("delete", "edit")]
    public async Task ChangeListKept_TheSameHalfSentTwiceGetsOneMoreRound(params string[] declared)
    {
        var run = await RunChangeListAsync("en", children => DeleteOnly(children, "delete", "edit"),
            children => [DeleteOnly(children, declared), RenameOnly(children, "edit"), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListKept_AListThatLacksTheActionThreeTimesHoldsNothing()
    {
        var run = await RunChangeListAsync("en", children => DeleteOnly(children, "delete", "edit"),
            children => [DeleteOnly(children, "delete", "edit"), DeleteOnly(children, "delete", "edit"), Text("en")]);

        run.ToolResults.Should().HaveCount(2, "the third incomplete list ends the turn");
        run.Result.Value.AiMessage.Should().Be(NotPreparedFor("en"));
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
    }

    [Fact]
    public async Task ChangeListKept_AKindThatTheModelSendsAgainReplacesTheKeptChange()
    {
        var run = await RunChangeListAsync("en", children => Declaring(Split(children[..4], []), "delete", "edit"),
            children => [Declaring(Split(children[4..], children[..4]), "delete", "edit"), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task ChangeListKept_AChangeWithItsOwnErrorIsNotKept()
    {
        var run = await RunChangeListAsync("en",
            children => Declaring(ChangeList(null, true, DeleteChange("delete", children[4..]), RenameChange("rename", [OneCharacterOff(children[0].Id)])), "delete", "edit"),
            children => [RenameOnly(children, "edit"), Text("en")]);

        ShouldHoldTheWholeSplit(run);
    }
}
