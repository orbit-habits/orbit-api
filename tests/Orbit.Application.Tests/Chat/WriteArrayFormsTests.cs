using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class WriteArrayFormsTests
{
    private const string Parent = "11111111-1111-4111-8111-111111111111";

    /// <summary>One call of each write kind, with the record id at {id} and the call number at {n}: the single form or the array form of one record.</summary>
    public static TheoryData<string, string, string> Kinds => new()
    {
        { "bulk_update_habits", """{"filter":{"habit_ids":["{id}"]},"updates":{"title":"Title {n}"}}""", "items" },
        { "move_habit_parent", """{"habit_id":"{id}","parent_id":"11111111-1111-4111-8111-111111111111"}""", "items" },
        { "unlog_habit", """{"habit_id":"{id}","date":"2026-01-01"}""", "items" },
        { "undo_skip_habit", """{"habit_id":"{id}","skip_id":"{id}"}""", "items" },
        { "duplicate_habit", """{"habit_id":"{id}"}""", "items" },
        { "link_goals_to_habit", """{"habit_id":"{id}","goal_ids":["{id}"]}""", "items" },
        { "update_checklist", """{"habit_id":"{id}","checklist_items":[{"text":"Step {n}","is_checked":false}]}""", "items" },
        { "create_goal", """{"title":"Goal {n}","target_value":1,"unit":"times"}""", "items" },
        { "update_goal", """{"goal_id":"{id}","title":"Goal {n}"}""", "items" },
        { "update_goal_status", """{"goal_id":"{id}","status":"Completed"}""", "items" },
        { "update_goal_progress", """{"goal_id":"{id}","current_value":{n}}""", "items" },
        { "delete_goal", """{"goal_id":"{id}"}""", "items" },
        { "create_tag", """{"name":"Tag {n}","color":"#ffffff"}""", "items" },
        { "update_tag", """{"tag_id":"{id}","name":"Tag {n}"}""", "items" },
        { "delete_tag", """{"tag_id":"{id}"}""", "items" },
        { "create_checklist_template", """{"name":"Template {n}","items":["One"]}""", "templates" },
        { "update_checklist_template", """{"template_id":"{id}","name":"Template {n}"}""", "templates" },
        { "delete_checklist_template", """{"template_id":"{id}"}""", "templates" },
        { "reorder_habits", """{"positions":[{"habit_id":"{id}","position":{n}}]}""", "positions" },
        { "reorder_goals", """{"positions":[{"goal_id":"{id}","position":{n}}]}""", "positions" },
        { "bulk_reschedule_habits", """{"items":[{"habit_id":"{id}","updates":{"due_date":"2026-02-01"}}]}""", "items" },
        { "assign_tags", """{"habit_id":"{id}","tag_ids":["11111111-1111-4111-8111-111111111111"]}""", "habit_ids" },
        { "restore_habits", """{"habit_ids":["{id}"]}""", "habit_ids" },
        { "restore_tags", """{"tag_ids":["{id}"]}""", "tag_ids" },
        { "delete_notifications", """{"action":"delete","notification_id":"{id}"}""", "notification_ids" },
        { "update_notifications", """{"action":"mark_read","notification_id":"{id}","notification_ids":null}""", "notification_ids" },
        { "manage_calendar_sync", """{"action":"dismiss_suggestion","suggestion_id":"{id}"}""", "suggestion_ids" },
        { "manage_api_keys", """{"action":"revoke","key_id":"{id}"}""", "key_ids" },
        { "link_habits_to_goal", """{"goal_id":"11111111-1111-4111-8111-111111111111","habit_ids":["{id}"]}""", "habit_ids" },
        { "bulk_delete_habits", """{"habit_ids":["{id}"]}""", "habit_ids" },
        { "bulk_skip_habits", """{"habit_ids":["{id}"],"date":"2026-01-01"}""", "habit_ids" },
        { "bulk_log_habits", """{"habit_ids":["{id}"],"date":"2026-01-01"}""", "habit_ids" },
        { "bulk_update_habit_emojis", """{"habit_ids":["{id}"],"emoji":"x"}""", "habit_ids" }
    };

    [Fact]
    public void Of_KnowsTheArrayFormOfEachKind() =>
        Kinds.Select(row => WriteArrayForms.Of((string)row[0]!)?.Field).Should().Equal(Kinds.Select(row => (string)row[2]!));

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Merge_EightyCallsOfOneKind_GiveOneArrayCallWithEightyRecords(string tool, string template, string field)
    {
        var calls = Enumerable.Range(1, 80).Select(number => Call(tool, template, number)).ToArray();

        var merge = WriteArrayForms.Merge(calls);

        merge.Absorbed.Should().HaveCount(79);
        var joined = merge.Joined.Should().ContainSingle().Subject;
        joined.Key.Should().Be("call_1");
        joined.Value.Name.Should().Be(tool);
        joined.Value.Args.GetProperty(field).GetArrayLength().Should().Be(80);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Merge_OneHundredAndOneCalls_LeaveOutTheOneOverTheCapAndKeepTheFirstHundred(string tool, string template, string field)
    {
        var calls = Enumerable.Range(1, 101).Select(number => Call(tool, template, number)).ToArray();

        var merge = WriteArrayForms.Merge(calls);

        merge.Absorbed.Should().HaveCount(99).And.NotContain("call_101");
        merge.Joined.Single().Value.Name.Should().Be(tool);
        merge.Joined.Single().Value.Args.GetProperty(field).GetArrayLength().Should().Be(100);
    }

    [Fact]
    public void Merge_EightyUpdatesWithEightyDifferentTitles_GiveOneBulkUpdateWithItsOwnTitleForEachHabit()
    {
        var calls = Enumerable.Range(1, 80).Select(number => Call("bulk_update_habits", """{"items":[{"habit_id":"{id}","updates":{"title":"Title {n}"},"tag_ids":["11111111-1111-4111-8111-111111111111"]}]}""", number)).ToArray();

        var items = WriteArrayForms.Merge(calls).Joined.Single().Value.Args.GetProperty("items").EnumerateArray().ToArray();

        items.Select(item => item.GetProperty("updates").GetProperty("title").GetString()).Should().Equal(Enumerable.Range(1, 80).Select(number => $"Title {number}"));
        items.Select(item => item.GetProperty("tag_ids").GetArrayLength()).Should().OnlyContain(count => count == 1);
        items.Select(item => item.GetProperty("updates").EnumerateObject().Select(property => property.Name).ToArray()).Should().OnlyContain(names => names.SequenceEqual(new[] { "title" }));
    }

    [Fact]
    public void Merge_CallsWithOtherSharedArguments_GiveOneCallForEachSetOfThem()
    {
        AiToolCall Assign(int number, string tag) => Call("assign_tags", $$"""{"habit_id":"{id}","tag_ids":["{{tag}}"]}""", number);

        var merge = WriteArrayForms.Merge([Assign(1, "a"), Assign(2, "b"), Assign(3, "a"), Assign(4, "b"), Assign(5, "c")]);

        merge.Joined.Keys.Should().Equal("call_1", "call_2");
        merge.Joined.Values.Select(call => call.Args.GetProperty("habit_ids").GetArrayLength()).Should().Equal(2, 2);
        merge.Absorbed.Should().Equal("call_3", "call_4");
    }

    [Theory]
    [InlineData("bulk_log_habits")]
    [InlineData("bulk_skip_habits")]
    public void Merge_EightyCallsWithEightyDates_GiveOneCallWithADateForEachHabit(string tool)
    {
        var start = new DateOnly(2026, 1, 1);
        var calls = Enumerable.Range(0, 80).Select(index => Call(tool,
            $$"""{"habit_ids":["{id}"],"date":"{{start.AddDays(index):yyyy-MM-dd}}"}""", index + 1)).ToArray();

        var merge = WriteArrayForms.Merge(calls);

        var joined = merge.Joined.Should().ContainSingle().Which.Value;
        joined.Name.Should().Be(tool);
        joined.Args.EnumerateObject().Should().ContainSingle().Which.Name.Should().Be(BulkItemsArgument.StoredName);
        var items = joined.Args.GetProperty(BulkItemsArgument.StoredName).EnumerateArray().ToArray();
        items.Select(item => item.GetProperty("date").GetString()).Should().OnlyHaveUniqueItems().And.HaveCount(80);
        items[79].GetProperty("habit_id").GetString().Should().Be(calls[79].Args.GetProperty("habit_ids")[0].GetString());
        merge.Absorbed.Should().HaveCount(79);
    }

    [Fact]
    public void Merge_ALogWithNoDateBesideLogsWithDates_StaysApart()
    {
        var merge = WriteArrayForms.Merge([Call("bulk_log_habits", """{"habit_ids":["{id}"]}""", 1),
            Call("bulk_log_habits", """{"habit_ids":["{id}"],"date":"2026-01-01"}""", 2), Call("bulk_log_habits", """{"habit_ids":["{id}"],"date":"2026-01-02"}""", 3)]);

        merge.Joined.Keys.Should().Equal("call_2");
        merge.Absorbed.Should().Equal("call_3");
    }

    [Fact]
    public void Merge_TextsAddedToChecklists_GiveOneEntryForEachText()
    {
        AiToolCall Add(string id, string text) => Raw("update_checklist", id, $$"""{"habit_id":"{{Parent}}","item_to_add":"{{text}}"}""");

        var merge = WriteArrayForms.Merge([Add("a", "Milk"), Add("b", "Eggs"), Add("c", "Milk")]);

        merge.Joined["a"].Args.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("item_to_add").GetString())
            .Should().Equal("Milk", "Eggs");
    }

    [Fact]
    public void Merge_TheSameRecordWithOtherValues_CannotJoinAndTheSameRecordWithEqualValuesJoinsOnce()
    {
        string One(string title) => $$$"""{"items":[{"habit_id":"{{{Parent}}}","updates":{"title":"{{{title}}}"}}]}""";
        var calls = new[] { Raw("bulk_update_habits", "a", One("Walk")), Raw("bulk_update_habits", "b", One("Walk")), Raw("bulk_update_habits", "c", One("Run")) };

        var merge = WriteArrayForms.Merge(calls);

        merge.Absorbed.Should().Equal("b");
        merge.Joined["a"].Args.GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void Merge_ALoneCallAndCallsOfOtherKinds_StayAsTheyAre()
    {
        var calls = new[] { Call("update_tag", """{"tag_id":"{id}"}""", 1), Call("delete_tag", """{"tag_id":"{id}"}""", 2), Call("update_habit", """{"habit_id":"{id}"}""", 3) };

        var merge = WriteArrayForms.Merge(calls);

        merge.Joined.Should().BeEmpty();
        merge.Absorbed.Should().BeEmpty();
    }

    private static AiToolCall Call(string name, string template, int number) =>
        Raw(name, $"call_{number}", template.Replace("{id}", new Guid(number, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]).ToString())
            .Replace("{n}", number.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static AiToolCall Raw(string name, string id, string args) => new(name, id, JsonDocument.Parse(args).RootElement.Clone());
}
