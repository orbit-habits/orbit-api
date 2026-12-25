using Orbit.Application.Tests.Chat;
using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// A preview holds at most one log, unlog or skip entry for one habit and date (thomasluizon/orbit-tickets#2908). The pipeline is
/// the real one, as in <c>OneCall</c>: the chat handler, the previewer, the pending store and the executor. Only the model is a double.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private Habit DayHabit(string schedule, string title, bool logged)
    {
        var habit = schedule switch
        {
            "daily" => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, title, FrequencyUnit.Day, 1, Today)).Value,
            "one time" => Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, _userId, title, null, null, Today)).Value,
            "count of 1" => Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, _userId, title, FrequencyUnit.Week, 1, Today)).Value,
            _ => Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, _userId, title, FrequencyUnit.Week, 3, Today)).Value
        };
        if (logged)
            habit.Log(Today).IsSuccess.Should().BeTrue();
        return habit;
    }

    private static AiToolCall DayCall(string write, string id, Habit habit, string? date = null) => write switch
    {
        "log" => Call("bulk_log_habits", id, date is null ? new { habit_ids = new[] { habit.Id } } : new { habit_ids = new[] { habit.Id }, date }),
        "skip" => Call("bulk_skip_habits", id, date is null ? new { habit_ids = new[] { habit.Id } } : new { habit_ids = new[] { habit.Id }, date }),
        "unlog" => Call("unlog_habit", id, new { items = new object[] { date is null ? new { habit_id = habit.Id } : new { habit_id = habit.Id, date } } }),
        _ => Call("undo_skip_habit", id, new { items = new[] { new { habit_id = habit.Id, skip_id = Guid.NewGuid() } } })
    };

    /// <summary>The entries that the cards of a turn hold for one habit: each card item that names it.</summary>
    private static int EntriesOf(IEnumerable<PendingAgentOperation> cards, Habit habit) =>
        cards.SelectMany(card => card.Items ?? []).Count(item => item.EntityId == habit.Id);

    private static ChatToolPipeline NewLoggedPipeline(CommandLog commands) => new(services => services.AddSingleton(commands)
        .AddSingleton(typeof(IPipelineBehavior<,>), typeof(CommandLogBehavior<,>)));

    [Fact]
    public async Task Handle_TheSameLogInTwoRoundsStaysOneEntry()
    {
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var habit = DayHabit("daily", "Stretch", logged: false);
        pipeline.Habits.Add(habit);

        var result = await RunTurnAsync(run, "Log Stretch", [DayCall("log", "first", habit)], [DayCall("log", "second", habit)]);

        result.IsSuccess.Should().BeTrue(result.Error);
        EntriesOf(result.Value.PendingOperations ?? [], habit).Should().Be(1);
    }

    [Fact]
    public async Task Revision_ADateEditThatPutsTwoEntriesOnOneHabitDayIsInvalidAndTheCardStays()
    {
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, _userId, "Stretch", FrequencyUnit.Day, 1, Today.AddDays(-1))).Value;
        pipeline.Habits.Add(habit);
        var yesterday = Today.AddDays(-1).ToString("yyyy-MM-dd");
        var today = Today.ToString("yyyy-MM-dd");
        var held = await RunTurnAsync(run, "Log Stretch yesterday and skip it today",
            [DayCall("log", "log", habit, yesterday), DayCall("skip", "skip", habit, today)]);
        _roundResults.Select(output => output.Error()).Should().OnlyContain(error => error == null);
        var card = held.Value.PendingOperations.Should().ContainSingle("a log of yesterday and a skip of today are two days").Subject;
        EntriesOf([card], habit).Should().Be(2);
        var before = _pendingOperationStore.GetExecution(_userId, card.Id)!.Arguments.GetRawText();
        var logged = card.Items!.Single(item => item.Fields.Any(field => field.Field == "date" && field.NewValue == yesterday));

        var revision = await run.Revisions.ReviseAsync(_userId, card.Id, new(card.PreviewFingerprint!, card.Items!.Select(item =>
            new RevisedPendingOperationItem(item.ItemId, item == logged ? JsonSerializer.SerializeToElement(new { date = today }) : null)).ToArray()), default);

        revision.IsSuccess.Should().BeFalse();
        revision.Error.Should().Be("invalid_revision");
        _pendingOperationStore.GetExecution(_userId, card.Id)!.Arguments.GetRawText().Should().Be(before);
    }
}
