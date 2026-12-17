using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The model sent an edit with no field beside the real change of the same habits (the unlog case of the 80-record proof on
/// api c01f81f5d, thomasluizon/orbit-tickets#2805). The edit prepared a second preview of 80 unchanged habits, or refused the turn.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiToolCall EmptyEdit(Habit[] children, bool perHabit) => new("bulk_update_habits", "empty",
        JsonSerializer.SerializeToElement(perHabit
            ? (object)new
            {
                orbit_write_complete = false,
                filter = new { search = "Water", is_completed = false },
                updates = (object?)null,
                items = children.Select(child => new { habit_id = child.Id, updates = new { clear_fields = Array.Empty<string>() }, clear_parent = false })
            }
            : new
            {
                orbit_write_complete = false,
                filter = new { habit_ids = children[..2].Select(child => child.Id) },
                updates = new { title = (string?)null, clear_fields = (string[]?)null },
                items = (object?)null
            }));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyEdit_BesideTheRealChangeLeavesOnePreviewOfTheRealChange(bool perHabit)
    {
        var run = await RunChangeListAsync("en", children =>
        {
            var real = WaterDelete(children, true, "delete");
            return real with { ToolCalls = [EmptyEdit(children, perHabit), .. real.ToolCalls!] };
        }, children => [WaterDelete(children, true, "delete"), Text("en")], message: DeleteOnlyMessage("en"));

        run.Result.Value.PendingOperations.Should().ContainSingle("an edit that sets no field is no change")
            .Subject.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
        (await run.Store.GetAwaitingAsync(UserId)).Should().ContainSingle();
        run.ToolResults.SelectMany(results => results).Where(result => !result.Success).SelectMany(ErrorsOf).Select(error => error.Code).Should().NotContain([ChangeListCompiler.RecordInTwoChanges, ChangeListCompiler.RecordsMissing]);
    }

    [Fact]
    public async Task EmptyEdit_AloneHoldsNoPreviewAndAsksTheModelForTheFields()
    {
        var run = await RunChangeListAsync("en",
            children => WaterDelete(children, false, "delete") with { ToolCalls = [EmptyEdit(children, perHabit: true)] },
            children => [Text("en")]);

        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        var result = run.ToolResults.Should().ContainSingle().Subject.Should().ContainSingle().Subject;
        result.Success.Should().BeFalse("an edit alone lost its fields, and the model must send them (the edit-each and move cases of the 80-record proof on api 4cb839f60)");
        result.Error.Should().Be(EmptyEdits.AloneCode);
    }

    [Theory]
    [InlineData("""{"habit_id":"00000000-0000-0000-0000-000000000001","clear_fields":["emoji"]}""", false)]
    [InlineData("""{"habit_id":"00000000-0000-0000-0000-000000000001","title":null,"clear_fields":[]}""", true)]
    [InlineData("""{"filter":{"all":true},"updates":{},"parent_habit_id":"00000000-0000-0000-0000-000000000002"}""", false)]
    [InlineData("""{"items":[{"habit_id":"a","updates":{}},{"habit_id":"b","updates":{},"tag_ids":[]}]}""", false)]
    [InlineData("""{"items":[{"habit_id":"a","updates":{}},{"habit_id":"b","updates":{},"clear_parent":true}]}""", false)]
    [InlineData("{}", false)]
    public void AnEditIsEmptyOnlyWhenItSelectsRecordsAndSetsNoField(string arguments, bool empty) =>
        EmptyEdits.IsEmpty(new ProposedChange("c1", arguments.Contains("\"habit_id\":\"0", StringComparison.Ordinal) ? "update_habit" : "bulk_update_habits",
            JsonDocument.Parse(arguments).RootElement)).Should().Be(empty);
}
