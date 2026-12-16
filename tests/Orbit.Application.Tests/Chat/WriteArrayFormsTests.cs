using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class WriteArrayFormsTests
{
    private const string Parent = "11111111-1111-4111-8111-111111111111";

    /// <summary>One call of each write kind, with the record id at {id} and the call number at {n}: the single form or the array form of one record.</summary>
    public static TheoryData<string, string, string, string> Kinds => new()
    {
        { "update_habit", """{"habit_id":"{id}","title":"Title {n}"}""", "bulk_update_habits", "items" },
        { "bulk_update_habits", """{"filter":{"habit_ids":["{id}"]},"updates":{"title":"Title {n}"}}""", "bulk_update_habits", "items" },
        { "move_habit_parent", """{"habit_id":"{id}","parent_id":"11111111-1111-4111-8111-111111111111"}""", "move_habit_parent", "items" },
        { "move_habit", """{"habit_id":"{id}","new_parent_id":"11111111-1111-4111-8111-111111111111"}""", "move_habit_parent", "items" },
        { "unlog_habit", """{"habit_id":"{id}","date":"2026-01-01"}""", "unlog_habit", "items" },
        { "undo_skip_habit", """{"habit_id":"{id}","skip_id":"{id}"}""", "undo_skip_habit", "items" },
        { "duplicate_habit", """{"habit_id":"{id}"}""", "duplicate_habit", "items" },
        { "link_goals_to_habit", """{"habit_id":"{id}","goal_ids":["{id}"]}""", "link_goals_to_habit", "items" },
        { "update_checklist", """{"habit_id":"{id}","checklist_items":[{"text":"Step {n}","is_checked":false}]}""", "update_checklist", "items" },
        { "create_goal", """{"title":"Goal {n}","target_value":1,"unit":"times"}""", "create_goal", "items" },
        { "update_goal", """{"goal_id":"{id}","title":"Goal {n}"}""", "update_goal", "items" },
        { "update_goal_status", """{"goal_id":"{id}","status":"Completed"}""", "update_goal_status", "items" },
        { "update_goal_progress", """{"goal_id":"{id}","current_value":{n}}""", "update_goal_progress", "items" },
        { "delete_goal", """{"goal_id":"{id}"}""", "delete_goal", "items" },
        { "create_tag", """{"name":"Tag {n}","color":"#ffffff"}""", "create_tag", "items" },
        { "update_tag", """{"tag_id":"{id}","name":"Tag {n}"}""", "update_tag", "items" },
        { "delete_tag", """{"tag_id":"{id}"}""", "delete_tag", "items" },
        { "create_checklist_template", """{"name":"Template {n}","items":["One"]}""", "create_checklist_template", "templates" },
        { "update_checklist_template", """{"template_id":"{id}","name":"Template {n}"}""", "update_checklist_template", "templates" },
        { "delete_checklist_template", """{"template_id":"{id}"}""", "delete_checklist_template", "templates" },
        { "reorder_habits", """{"positions":[{"habit_id":"{id}","position":{n}}]}""", "reorder_habits", "positions" },
        { "reorder_goals", """{"positions":[{"goal_id":"{id}","position":{n}}]}""", "reorder_goals", "positions" },
        { "bulk_reschedule_habits", """{"items":[{"habit_id":"{id}","updates":{"due_date":"2026-02-01"}}]}""", "bulk_reschedule_habits", "items" },
        { "assign_tags", """{"habit_id":"{id}","tag_ids":["11111111-1111-4111-8111-111111111111"]}""", "assign_tags", "habit_ids" },
        { "restore_habits", """{"habit_ids":["{id}"]}""", "restore_habits", "habit_ids" },
        { "restore_tags", """{"tag_ids":["{id}"]}""", "restore_tags", "tag_ids" },
        { "delete_notifications", """{"action":"delete","notification_id":"{id}"}""", "delete_notifications", "notification_ids" },
        { "update_notifications", """{"action":"mark_read","notification_id":"{id}","notification_ids":null}""", "update_notifications", "notification_ids" },
        { "manage_calendar_sync", """{"action":"dismiss_suggestion","suggestion_id":"{id}"}""", "manage_calendar_sync", "suggestion_ids" },
        { "manage_api_keys", """{"action":"revoke","key_id":"{id}"}""", "manage_api_keys", "key_ids" },
        { "link_habits_to_goal", """{"goal_id":"11111111-1111-4111-8111-111111111111","habit_ids":["{id}"]}""", "link_habits_to_goal", "habit_ids" },
        { "delete_habit", """{"habit_id":"{id}"}""", "bulk_delete_habits", "habit_ids" },
        { "bulk_delete_habits", """{"habit_ids":["{id}"]}""", "bulk_delete_habits", "habit_ids" },
        { "skip_habit", """{"habit_id":"{id}","date":"2026-01-01"}""", "bulk_skip_habits", "habit_ids" },
        { "bulk_skip_habits", """{"habit_ids":["{id}"],"date":"2026-01-01"}""", "bulk_skip_habits", "habit_ids" },
        { "log_habit", """{"habit_id":"{id}","date":"2026-01-01"}""", "bulk_log_habits", "habit_ids" },
        { "bulk_log_habits", """{"habit_ids":["{id}"],"date":"2026-01-01"}""", "bulk_log_habits", "habit_ids" },
        { "bulk_update_habit_emojis", """{"habit_ids":["{id}"],"emoji":"x"}""", "bulk_update_habit_emojis", "habit_ids" }
    };

    [Fact]
    public void Kinds_NameEveryToolOfTheTableOnceExceptTheCreateMerge()
    {
        var named = Kinds.Select(row => (string)row[0]!).ToArray();

        WriteArrayForms.Tools.Where(tool => WriteArrayForms.Of(tool)!.Shape != ArrayShape.Created).Should().BeEquivalentTo(named);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Merge_EightyCallsOfOneKind_GiveOneArrayCallWithEightyRecords(string tool, string template, string target, string field)
    {
        var calls = Enumerable.Range(1, 80).Select(number => Call(tool, template, number)).ToArray();

        var merge = WriteArrayForms.Merge(calls);

        merge.Refused.Should().BeEmpty();
        merge.Absorbed.Should().HaveCount(79);
        var joined = merge.Joined.Should().ContainSingle().Subject;
        joined.Key.Should().Be("call_1");
        joined.Value.Name.Should().Be(target);
        joined.Value.Args.GetProperty(field).GetArrayLength().Should().Be(80);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Merge_OneHundredAndOneCalls_RefuseTheOneOverTheCapAndKeepTheFirstHundred(string tool, string template, string target, string field)
    {
        var calls = Enumerable.Range(1, 101).Select(number => Call(tool, template, number)).ToArray();

        var merge = WriteArrayForms.Merge(calls);

        merge.Refused.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, WriteRefusal>("call_101",
            new WriteRefusal(WriteArrayForms.TooManyItems, target, field)));
        merge.Joined.Single().Value.Args.GetProperty(field).GetArrayLength().Should().Be(100);
    }

    [Fact]
    public void Merge_EightyUpdatesWithEightyDifferentTitles_GiveOneBulkUpdateWithItsOwnTitleForEachHabit()
    {
        var calls = Enumerable.Range(1, 80).Select(number => Call("update_habit", """{"habit_id":"{id}","title":"Title {n}","tag_ids":["11111111-1111-4111-8111-111111111111"]}""", number)).ToArray();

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

        merge.Refused.Should().BeEmpty();
        merge.Joined.Keys.Should().Equal("call_1", "call_2");
        merge.Joined.Values.Select(call => call.Args.GetProperty("habit_ids").GetArrayLength()).Should().Equal(2, 2);
        merge.Absorbed.Should().Equal("call_3", "call_4");
    }

    [Theory]
    [InlineData("log_habit", "bulk_log_habits")]
    [InlineData("skip_habit", "bulk_skip_habits")]
    public void Merge_EightyCallsWithEightyDates_GiveOneCallWithADateForEachHabit(string tool, string target)
    {
        var start = new DateOnly(2026, 1, 1);
        var calls = Enumerable.Range(0, 80).Select(index => Call(tool,
            $$"""{"habit_id":"{id}","date":"{{start.AddDays(index):yyyy-MM-dd}}"}""", index + 1)).ToArray();

        var merge = WriteArrayForms.Merge(calls);

        var joined = merge.Joined.Should().ContainSingle().Which.Value;
        joined.Name.Should().Be(target);
        joined.Args.EnumerateObject().Should().ContainSingle().Which.Name.Should().Be(BulkItemsArgument.StoredName);
        var items = joined.Args.GetProperty(BulkItemsArgument.StoredName).EnumerateArray().ToArray();
        items.Select(item => item.GetProperty("date").GetString()).Should().OnlyHaveUniqueItems().And.HaveCount(80);
        items[79].GetProperty("habit_id").GetString().Should().Be(calls[79].Args.GetProperty("habit_id").GetString());
        merge.Absorbed.Should().HaveCount(79);
        merge.Refused.Should().BeEmpty();
    }

    [Fact]
    public void Merge_ALogWithNoDateBesideLogsWithDates_StaysApart()
    {
        var merge = WriteArrayForms.Merge([Call("log_habit", """{"habit_id":"{id}"}""", 1),
            Call("log_habit", """{"habit_id":"{id}","date":"2026-01-01"}""", 2), Call("log_habit", """{"habit_id":"{id}","date":"2026-01-02"}""", 3)]);

        merge.Joined.Keys.Should().Equal("call_2");
        merge.Absorbed.Should().Equal("call_3");
        merge.Refused.Should().BeEmpty();
    }

    [Fact]
    public void Merge_TextsAddedToChecklists_GiveOneEntryForEachText()
    {
        AiToolCall Add(string id, string text) => Raw("update_checklist", id, $$"""{"habit_id":"{{Parent}}","item_to_add":"{{text}}"}""");

        var merge = WriteArrayForms.Merge([Add("a", "Milk"), Add("b", "Eggs"), Add("c", "Milk")]);

        merge.Refused.Should().BeEmpty();
        merge.Joined["a"].Args.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("item_to_add").GetString())
            .Should().Equal("Milk", "Eggs");
    }

    [Fact]
    public void Merge_TheSameRecordWithOtherValues_CannotJoinAndTheSameRecordWithEqualValuesJoinsOnce()
    {
        string One(string title) => $$"""{"habit_id":"{{Parent}}","title":"{{title}}"}""";
        var calls = new[] { Raw("update_habit", "a", One("Walk")), Raw("update_habit", "b", One("Walk")), Raw("update_habit", "c", One("Run")) };

        var merge = WriteArrayForms.Merge(calls);

        merge.Refused.Should().ContainSingle().Which.Key.Should().Be("c");
        merge.Joined["a"].Args.GetProperty("items").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void Merge_ALoneCallAndCallsOfOtherKinds_StayAsTheyAre()
    {
        var calls = new[] { Call("update_tag", """{"tag_id":"{id}"}""", 1), Call("delete_tag", """{"tag_id":"{id}"}""", 2), Call("update_habit", """{"habit_id":"{id}"}""", 3) };

        var merge = WriteArrayForms.Merge(calls);

        merge.Joined.Should().BeEmpty();
        merge.Absorbed.Should().BeEmpty();
        merge.Refused.Should().BeEmpty();
    }

    private static AiToolCall Call(string name, string template, int number) =>
        Raw(name, $"call_{number}", template.Replace("{id}", new Guid(number, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]).ToString())
            .Replace("{n}", number.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static AiToolCall Raw(string name, string id, string args) => new(name, id, JsonDocument.Parse(args).RootElement.Clone());

    private const string Today = "2026-12-16";
    private const string HabitA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string HabitB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    private static AiToolCall Raw(string tool, string json) => new(tool, "held", JsonSerializer.SerializeToElement(JsonDocument.Parse(json).RootElement));

    [Fact]
    public void WithoutHeld_ARecordWithTheSameDateCountsOneTimeWhetherTheDateIsWrittenOrNot()
    {
        var held = new[] { Raw("unlog_habit", $$"""{"items":[{"habit_id":"{{HabitA}}"},{"habit_id":"{{HabitB}}"}]}""") };
        var call = Raw("unlog_habit", $$"""{"items":[{"date":"{{Today}}","habit_id":"{{HabitB}}"},{"habit_id":"{{HabitA}}","date":"{{Today}}"}]}""");

        WriteArrayForms.WithoutHeld(call, held, Today).Should().BeNull();
    }

    [Fact]
    public void WithoutHeld_ARecordWithOtherValuesStaysAsAnotherChange()
    {
        var held = new[] { Raw("unlog_habit", $$"""{"items":[{"habit_id":"{{HabitA}}","date":"2026-12-15"}]}""") };
        var call = Raw("unlog_habit", $$"""{"items":[{"habit_id":"{{HabitA}}"},{"habit_id":"{{HabitB}}"}]}""");

        var rest = WriteArrayForms.WithoutHeld(call, held, Today)!;

        rest.Args.GetProperty("items").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void WithoutHeld_TwoDifferentUpdatesOfOneHabitAreNotMergedAway()
    {
        var held = new[] { Raw("bulk_update_habits", $$$"""{"items":[{"habit_id":"{{{HabitA}}}","updates":{"description":"One"}}]}""") };
        var call = Raw("update_habit", $$"""{"habit_id":"{{HabitA}}","description":"Two"}""");

        var rest = WriteArrayForms.WithoutHeld(call, held, Today)!;

        rest.Name.Should().Be("update_habit");
        rest.Args.GetProperty("description").GetString().Should().Be("Two");
    }

    [Fact]
    public void WithoutHeld_OnlyTheRecordsThatAreNewStayInTheCall()
    {
        var held = new[] { Raw("bulk_delete_habits", $$"""{"habit_ids":["{{HabitA}}"]}""") };
        var call = Raw("bulk_delete_habits", $$"""{"habit_ids":["{{HabitA}}","{{HabitB}}"]}""");

        var rest = WriteArrayForms.WithoutHeld(call, held, Today)!;

        rest.Args.GetProperty("habit_ids").EnumerateArray().Select(id => id.GetString()).Should().Equal(HabitB);
    }
}
