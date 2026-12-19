using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Models;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>One preview holds one log, unlog or skip of a habit on a date (thomasluizon/orbit-tickets#2908).</summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    public static TheoryData<string, string, string, bool> DayPairs()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (var schedule in new[] { "daily", "onetime", "weekly1", "weekly3" })
            foreach (var (first, second) in new[] { ("log", "skip"), ("skip", "log"), ("log", "unlog"), ("unlog", "log"),
                ("unlog", "skip"), ("skip", "unlog"), ("undo", "log"), ("undo", "skip") })
                foreach (var changePlan in new[] { true, false })
                    data.Add(schedule, first, second, changePlan);
        return data;
    }

    private Habit DayHabit(ChatToolPipeline pipeline, string schedule, string title = "Alpha", DateOnly? due = null)
    {
        var (kind, unit, quantity) = schedule switch
        {
            "daily" => (HabitSchedule.Recurring, (FrequencyUnit?)FrequencyUnit.Day, (int?)1),
            "onetime" => (HabitSchedule.OneTime, null, null),
            _ => (HabitSchedule.Flexible, FrequencyUnit.Week, schedule == "weekly1" ? 1 : 3)
        };
        var habit = Habit.Create(new HabitCreateParams(kind, _userId, title, unit, quantity, due ?? Today)).Value;
        pipeline.Habits.Add(habit);
        return habit;
    }

    private static AiToolCall DayCall(string write, string id, Habit habit, Guid skipId = default) => write switch
    {
        "unlog" => Call("unlog_habit", id, new { habit_id = habit.Id }),
        "undo" => Call("undo_skip_habit", id, new { habit_id = habit.Id, skip_id = skipId }),
        _ => Call($"bulk_{write}_habits", id, new { habit_ids = new[] { habit.Id } })
    };

    [Theory]
    [MemberData(nameof(DayPairs))]
    public async Task Handle_TwoWritesOnOneHabitDayShareAPreviewOnlyWhenApprovalWritesBoth(
        string schedule, string first, string second, bool changePlan)
    {
        _changePlan = changePlan;
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(new CommandLog(), pipeline);
        pipeline.UnitOfWork.PassThroughTransactions<Result<Orbit.Application.Chat.Tools.ToolResult>>();
        var habit = DayHabit(pipeline, schedule);
        var skipId = Guid.Empty;
        if (first == "unlog" || second == "unlog")
            habit.Log(Today);
        if (first == "undo")
            skipId = (await pipeline.Mediator.Send(new SkipHabitCommand(_userId, habit.Id))).Value.SkipId;
        AiToolCall[][] next = [[DayCall(second, "second", habit)], [DayCall(first, "again", habit, skipId)]];
        var result = await RunRoundsAsync(run, "Change today", DayCall(first, "first", habit, skipId), changePlan ? next : next[..1]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var card = result.Value.PendingOperations?.SingleOrDefault();
        var entries = card?.Items!.Count(item => item.EntityId == habit.Id) ?? 0;
        if (first == "undo")
        {
            entries.Should().BeLessThan(2);
            return;
        }
        var allowed = schedule == "weekly3" && (first == "skip" || second == "skip");
        entries.Should().Be(allowed ? 2 : 1);
        var stored = _pendingOperationStore.GetExecution(_userId, card!.Id)!;
        if (!allowed)
        {
            if ((first, second) != ("log", "unlog") || schedule == "weekly3")
                stored.OperationId.Should().Be(DayCall(first, "kept", habit).Name);
            return;
        }
        var confirmation = _pendingOperationStore.Confirm(_userId, card.Id)!;
        var approved = await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, stored.OperationId, stored.Arguments, stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, approved.Operation.PolicyReason);
        var logs = habit.Logs.Where(log => !log.IsDeleted && log.Date == Today).ToArray();
        logs.Count(log => log.Value == 0).Should().Be(1, "the skip is written");
        logs.Count(log => log.Value > 0).Should().Be(first == "log" || second == "log" ? 1 : 0, "the other change is written");
    }

    [Theory]
    [InlineData("daily", true, 1)]
    [InlineData("daily", false, 1)]
    [InlineData("weekly3", false, 2)]
    public async Task Handle_TwoWritesOnOneHabitDayInOneResponseFollowTheSameRule(string schedule, bool changePlan, int expected)
    {
        _changePlan = changePlan;
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(new CommandLog(), pipeline);
        var habit = DayHabit(pipeline, schedule);
        var result = await RunTurnAsync(run, "Change today", [DayCall("skip", "first", habit), DayCall("log", "second", habit), DayCall("log", "twin", habit)],
            changePlan ? [[DayCall("log", "again", habit)]] : []);
        result.Value.PendingOperations.Should().ContainSingle().Which.Items.Should().HaveCount(expected);
        _roundResults.Any(item => item.Id == "twin" && !item.Success).Should().Be(expected == 1, "a joined log shares the refusal");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_AWriteThatSelectsByNameOrNamesMoreHabitsKeepsOneEntryForEachHabitDay(bool changePlan)
    {
        _changePlan = changePlan;
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(new CommandLog(), pipeline);
        var (alpha, beta, gamma) = (DayHabit(pipeline, "daily"), DayHabit(pipeline, "daily", "Beta"), DayHabit(pipeline, "daily", "Gamma"));
        var byName = new { filter = new { search = "Alpha" } };
        var result = await RunRoundsAsync(run, "Change today", DayCall("log", "first", alpha),
            [Call("bulk_log_habits", "same-kind", byName)],
            [Call("bulk_skip_habits", "by-name", byName)],
            [DayCall("skip", "single-alpha", alpha), DayCall("skip", "single-beta", beta)],
            [DayCall("skip", "rest", beta), DayCall("skip", "rest-gamma", gamma)]);

        var card = result.Value.PendingOperations.Should().ContainSingle().Subject;
        card.Items!.Select(item => item.EntityId).Should().BeEquivalentTo(new Guid?[] { alpha.Id, beta.Id, gamma.Id });
        var refused = _roundResults.Where(item => !item.Success).Select(item => JsonSerializer.Serialize(item)).ToArray();
        refused.Should().HaveCount(3, "only a call that joined a refused call gets the refusal").And.OnlyContain(item => item.Contains("Alpha") && item.Contains("2026-04-03"));
        if (changePlan)
            refused.Should().OnlyContain(item => item.Contains("record_in_two_changes"));
    }

    [Fact]
    public async Task Handle_ACallGetsTheRefusalOfItsOwnGroupWhenTwoDatedGroupsGoOverTheCap()
    {
        _changePlan = false;
        using var pipeline = new ChatToolPipeline();
        var ids = Enumerable.Range(0, 107).Select(index => DayHabit(pipeline, "daily", $"H{index:000}", Today.AddDays(-1)).Id).ToArray();
        AiToolCall Skip(string id, Range range, int day) => Call("bulk_skip_habits", id, new { habit_ids = ids[range], date = $"2026-04-0{day}" });
        await RunRoundsAsync(BuildOneCallRun(new CommandLog(), pipeline), "Change today", Call("bulk_log_habits", "first", new { habit_ids = ids[..1] }),
            [Skip("a", ..60, 3), Skip("b", 60..61, 3), Skip("c", 61..106, 2), Skip("d", 106.., 2)]);
        _roundResults.Where(item => !item.Success).Select(item => item.Id).Should().BeEquivalentTo("a", "b");
    }

    [Fact]
    public async Task Revision_ADateEditThatPutsTwoEntriesOnOneHabitDayIsInvalid()
    {
        using var pipeline = new ChatToolPipeline();
        var run = BuildOneCallRun(new CommandLog(), pipeline);
        var habit = DayHabit(pipeline, "daily", due: Today.AddDays(-1));
        var result = await RunRoundsAsync(run, "Log yesterday and skip today",
            Call("bulk_log_habits", "first", new { habit_ids = new[] { habit.Id }, date = "2026-04-02" }),
            [DayCall("skip", "second", habit)]);
        var card = result.Value.PendingOperations.Should().ContainSingle().Subject;
        card.Items.Should().HaveCount(2);

        var revision = await run.Revisions.ReviseAsync(_userId, card.Id, new(card.PreviewFingerprint!,
            card.Items!.Select((item, index) => new RevisedPendingOperationItem(item.ItemId,
                index == 0 ? JsonSerializer.SerializeToElement(new { date = "2026-04-03" }) : null)).ToArray()), default);

        revision.Error.Should().Be("invalid_revision");
        _pendingOperationStore.GetExecution(_userId, card.Id)!.PreviewFingerprint.Should().Be(card.PreviewFingerprint);
    }
}
