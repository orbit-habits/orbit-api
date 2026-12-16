using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class BulkToolRepeatGuardTests
{
    private const string First = "00000000-0000-0000-0000-000000000001";
    private const string Second = "00000000-0000-0000-0000-000000000002";

    [Theory]
    [InlineData("update_habit", "bulk_update_habits")]
    [InlineData("log_habit", "bulk_log_habits")]
    [InlineData("skip_habit", "bulk_skip_habits")]
    [InlineData("delete_habit", "bulk_delete_habits")]
    [InlineData("update_checklist", "update_checklist")]
    [InlineData("move_habit_parent", "move_habit_parent")]
    [InlineData("move_habit", "move_habit_parent")]
    [InlineData("update_tag", "update_tag")]
    public void FindRedirects_TheSecondCallOfAKind_ReturnsTheToolOfTheKindWhateverTheArguments(string name, string kind)
    {
        var calls = new[]
        {
            Call(name, "call_1", $$"""{"habit_id":"{{First}}","tag_id":"{{First}}","title":"One"}"""),
            Call(name, "call_2", $$"""{"habit_id":"{{Second}}","tag_id":"{{Second}}","title":"Two"}""")
        };

        var redirects = BulkToolRepeatGuard.FindRedirects(calls);

        redirects.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("call_2", kind));
    }

    [Fact]
    public void FindRedirects_OneCallOfEachKind_DoesNotFire()
    {
        var calls = new[]
        {
            Call("update_habit", "call_1", $$"""{"habit_id":"{{First}}","title":"One"}"""),
            Call("log_habit", "call_2", $$"""{"habit_id":"{{First}}"}"""),
            Call("skip_habit", "call_3", $$"""{"habit_id":"{{First}}"}""")
        };

        BulkToolRepeatGuard.FindRedirects(calls).Should().BeEmpty();
    }

    [Fact]
    public void FindRedirects_ACallThatNamesNoRecord_StaysApart()
    {
        var calls = new[] { Call("manage_calendar_sync", "call_1", """{"action":"list"}"""), Call("manage_calendar_sync", "call_2", """{"action":"list"}""") };

        BulkToolRepeatGuard.FindRedirects(calls).Should().BeEmpty();
    }

    [Fact]
    public void FindRedirects_TheCreationKind_IsNoRedirectBecauseItJoinsInTheCreateMerge()
    {
        var calls = new[] { Call("create_habit", "call_1", """{"title":"One"}"""), Call("create_habit", "call_2", """{"title":"Two"}""") };

        BulkToolRepeatGuard.FindRedirects(calls).Should().BeEmpty();
    }

    [Fact]
    public void FindRedirects_AKindThatWentOverTheCap_LeavesTheRestToASecondCall()
    {
        var calls = new[] { Call("update_tag", "call_1", $$"""{"tag_id":"{{First}}"}"""), Call("update_tag", "call_2", $$"""{"tag_id":"{{Second}}"}""") };

        BulkToolRepeatGuard.FindRedirects(calls, null, new HashSet<string> { "update_tag" }).Should().BeEmpty();
    }

    [Fact]
    public void FindRedirects_AnEqualCallOfEarlierRounds_IsALoopFromTheThirdCall()
    {
        var previous = new[]
        {
            Call("update_habit", "old_1", $$"""{"habit_id":"{{First}}","description":"Shared"}"""),
            Call("update_habit", "old_2", $$"""{"habit_id":"{{Second}}","description":"Shared"}""")
        };
        var same = Call("update_habit", "call_3", $$"""{"habit_id":"{{First}}","description":"Shared"}""");
        var other = Call("update_habit", "call_4", $$"""{"habit_id":"{{First}}","description":"Other"}""");

        BulkToolRepeatGuard.FindRedirects([same], previous).Should().ContainKey("call_3");
        BulkToolRepeatGuard.FindRedirects([other], previous).Should().BeEmpty();
    }

    private static AiToolCall Call(string name, string id, string args) =>
        new(name, id, JsonDocument.Parse(args).RootElement.Clone());
}
