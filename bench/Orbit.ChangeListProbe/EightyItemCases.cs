using System.Text.Json;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.ChangeListProbe;

/// <summary>
/// The 80-item case of each write kind, run offline through the code merge of the chat turn. One case sends 80 single calls of one kind, as a
/// model that loops would, and expects 1 write call that holds 80 records. No request leaves the process. The tests of
/// <c>WriteArrayFormsTests</c> assert the same count for every kind; an evaluation round measures the model on staging.
/// </summary>
internal static class EightyItemCases
{
    private const string Parent = "11111111-1111-4111-8111-111111111111";

    private static readonly (string Tool, string Template)[] Cases =
    [
        ("update_habit", """{"habit_id":"{id}","title":"Title {n}"}"""),
        ("move_habit_parent", $$"""{"habit_id":"{id}","parent_id":"{{Parent}}"}"""),
        ("move_habit", $$"""{"habit_id":"{id}","new_parent_id":"{{Parent}}"}"""),
        ("unlog_habit", """{"habit_id":"{id}","date":"2026-01-01"}"""),
        ("undo_skip_habit", """{"habit_id":"{id}","skip_id":"{id}"}"""),
        ("duplicate_habit", """{"habit_id":"{id}"}"""),
        ("link_goals_to_habit", """{"habit_id":"{id}","goal_ids":["{id}"]}"""),
        ("update_checklist", """{"habit_id":"{id}","checklist_items":[{"text":"Step {n}","is_checked":false}]}"""),
        ("create_goal", """{"title":"Goal {n}","target_value":1,"unit":"times"}"""),
        ("update_goal", """{"goal_id":"{id}","title":"Goal {n}"}"""),
        ("update_goal_status", """{"goal_id":"{id}","status":"Completed"}"""),
        ("update_goal_progress", """{"goal_id":"{id}","current_value":{n}}"""),
        ("delete_goal", """{"goal_id":"{id}"}"""),
        ("create_tag", """{"name":"Tag {n}","color":"#ffffff"}"""),
        ("update_tag", """{"tag_id":"{id}","name":"Tag {n}"}"""),
        ("delete_tag", """{"tag_id":"{id}"}"""),
        ("create_checklist_template", """{"name":"Template {n}","items":["One"]}"""),
        ("update_checklist_template", """{"template_id":"{id}","name":"Template {n}"}"""),
        ("delete_checklist_template", """{"template_id":"{id}"}"""),
        ("assign_tags", $$"""{"habit_id":"{id}","tag_ids":["{{Parent}}"]}"""),
        ("restore_habits", """{"habit_ids":["{id}"]}"""),
        ("restore_tags", """{"tag_ids":["{id}"]}"""),
        ("delete_notifications", """{"action":"delete","notification_id":"{id}"}"""),
        ("update_notifications", """{"action":"mark_read","notification_id":"{id}"}"""),
        ("manage_calendar_sync", """{"action":"dismiss_suggestion","suggestion_id":"{id}"}"""),
        ("manage_api_keys", """{"action":"revoke","key_id":"{id}"}"""),
        ("delete_habit", """{"habit_id":"{id}"}"""),
        ("skip_habit", """{"habit_id":"{id}","date":"2026-01-01"}"""),
        ("log_habit", """{"habit_id":"{id}","date":"2026-01-01"}"""),
        ("bulk_update_habit_emojis", """{"habit_ids":["{id}"],"emoji":"x"}""")
    ];

    public static int Run()
    {
        var failures = 0;
        foreach (var (tool, template) in Cases)
        {
            var calls = Enumerable.Range(1, 80).Select(number => new AiToolCall(tool, $"call_{number}", JsonDocument.Parse(
                template.Replace("{id}", new Guid(number, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]).ToString()).Replace("{n}", number.ToString())).RootElement.Clone())).ToArray();
            var merge = WriteArrayForms.Merge(calls);
            var form = WriteArrayForms.Of(tool)!;
            var records = merge.Joined.Count == 1 ? merge.Joined.Single().Value.Args.GetProperty(form.Field).GetArrayLength() : 0;
            var pass = merge.Joined.Count == 1 && merge.Refused.Count == 0 && records == 80;
            failures += pass ? 0 : 1;
            Console.WriteLine($"CASE kind={form.Target} sent={tool} calls=80 write_calls={merge.Joined.Count} records={records} refused={merge.Refused.Count} result={(pass ? "pass" : "fail")}");
        }
        Console.WriteLine($"EIGHTY cases={Cases.Length} failures={failures}");
        return failures == 0 ? 0 : 1;
    }
}
