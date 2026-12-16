using FluentAssertions;
using Orbit.Application.Chat.Models;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A record that two rounds of one turn name with the same values counts one time in the one approval
/// (thomasluizon/orbit-tickets#2805). The pipeline is the real one, as in <c>OneCall</c>.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private const string UnlogRequest = "Desfaça a conclusão de hoje dos meus 80 hábitos que começam com \"Lote\".";

    [Fact]
    public async Task Handle_TheSameEightyRecordsInTwoRoundsGiveOnePreviewOfEightyRecords()
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var world = new OneCallWorld(pipeline, _userId, Today);
        world.AddHabits(logged: true);
        var date = Today.ToString("yyyy-MM-dd");
        var first = Call("unlog_habit", "first", new { items = world.Habits.Select(habit => new { habit_id = habit.Id }) });
        var second = Call("unlog_habit", "second", new { items = world.Habits.AsEnumerable().Reverse().Select(habit => new { habit_id = habit.Id, date }) });

        var result = await RunRoundsAsync(run, UnlogRequest, first, [second]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        PreviewedRecords(pending, "items").Should().Be(EightyRecords);
        run.Reached.Should().ContainSingle("the second round adds no record");
        commands.Names.Should().NotContain(name => name.EndsWith("Command"), "nothing writes before approval");
    }

    [Theory]
    [InlineData(80)]
    [InlineData(40)]
    public async Task Handle_ALogOfHabitsThatAreLoggedBesideTheirUndoGivesOnePreviewWithEachHabitOneTime(int logged)
    {
        var commands = new CommandLog();
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(commands, pipeline);
        var world = new OneCallWorld(pipeline, _userId, Today);
        world.AddHabits(logged: true);
        foreach (var habit in world.Habits.Skip(logged))
            habit.Logs.ToList().ForEach(log => habit.Unlog(log.Date));
        var ids = world.Habits.Select(habit => habit.Id).ToArray();
        AiToolCall Log(string id) => Call("bulk_log_habits", id, new { habit_ids = ids });
        var unlog = Call("unlog_habit", "unlog", new { items = world.Habits.Take(logged).Select(habit => new { habit_id = habit.Id }) });

        var result = await RunRoundsAsync(run, UnlogRequest, Log("log-1"), [unlog], [Log("log-2")]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var pending = result.Value.PendingOperations.Should().ContainSingle().Subject;
        pending.Items!.Should().HaveCount(EightyRecords,
            "a log of a logged habit changes nothing, and a log of a habit that is not logged stays");
        pending.Items.Select(item => item.EntityId).Should().OnlyHaveUniqueItems();
    }
}
