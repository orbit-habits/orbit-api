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
/// A preview of one turn holds at most one log, unlog or skip entry for one habit and date, and a count habit holds a skip beside a
/// completion or beside its undo when the remaining count covers both (thomasluizon/orbit-tickets#2908). The pipeline is the real
/// one, as in <c>OneCall</c>: the chat handler, the previewer, the pending store and the executor. Only the model is a double.
/// </summary>
public sealed partial class ChatWriteHoldHandlerTests
{
    private static readonly string[] DaySchedules = ["daily", "one time", "count of 1", "count of 3"];
    private static readonly string[] DayWrites = ["log", "unlog", "skip", "undo skip"];

    private static readonly (string First, string Second)[] DayPairs =
    [
        ("log", "skip"), ("skip", "log"), ("log", "unlog"), ("unlog", "log"),
        ("unlog", "skip"), ("skip", "unlog"), ("undo skip", "log"), ("undo skip", "skip")
    ];

    public static TheoryData<string, string, string, bool> DayPairCases()
    {
        var cases = new TheoryData<string, string, string, bool>();
        foreach (var schedule in DaySchedules)
            foreach (var (first, second) in DayPairs)
                foreach (var plan in new[] { true, false })
                    cases.Add(schedule, first, second, plan);
        return cases;
    }

    /// <summary>The pairs of a count habit that approval writes in full today, and that the rule keeps: a skip beside a log or an undo, with the count left.</summary>
    private static bool HoldsBoth(string schedule, string first, string second) =>
        schedule == "count of 3" && (first, second) is ("log", "skip") or ("skip", "log") or ("unlog", "skip") or ("skip", "unlog");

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

    private async Task ApprovesAsync(OneCallRun run, PendingAgentOperation card, string because)
    {
        var approved = await ApproveAsync(run, card);
        approved.Operation.Status.Should().Be(AgentOperationStatus.Succeeded,
            $"{because}: {approved.Operation.OperationId} {approved.Operation.ErrorCode} {approved.Operation.PolicyReason} {approved.Operation.Summary} {JsonSerializer.Serialize(approved.Operation.Payload)}");
    }

    private async Task<AgentExecuteOperationResponse> ApproveAsync(OneCallRun run, PendingAgentOperation card)
    {
        var stored = _pendingOperationStore.GetExecution(_userId, card.Id)!;
        var confirmation = _pendingOperationStore.Confirm(_userId, card.Id)!;
        return await run.Executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, stored.OperationId, stored.Arguments,
            stored.Surface, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
    }

    private static ChatToolPipeline NewLoggedPipeline(CommandLog commands) => new(services => services.AddSingleton(commands)
        .AddSingleton(typeof(IPipelineBehavior<,>), typeof(CommandLogBehavior<,>)));

    private string RoundCodes() => JsonSerializer.Serialize(_roundResults.Select(item => new { item.Error, item.Payload }));

    /// <summary>The pairs that the rule refuses on the state of the matrix: two kinds on one habit day, but a log and an undo of a habit that is logged, which a dated habit never holds twice.</summary>
    private static bool RefusedPair(string schedule, string first, string second) =>
        first != "undo skip" && second != "undo skip" && !HoldsBoth(schedule, first, second)
        && ((first, second) is not (("log", "unlog") or ("unlog", "log")) || schedule.StartsWith("count", StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(DayPairCases))]
    public async Task Handle_TwoWritesOnOneHabitDayHoldOneEntryUnlessACountHabitCoversBoth(string schedule, string first, string second, bool plan)
    {
        _changePlan = plan;
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var habit = DayHabit(schedule, "Stretch", logged: first == "unlog" || second == "unlog");
        pipeline.Habits.Add(habit);

        var result = await RunTurnAsync(run, "Change Stretch for today", [DayCall(first, "first", habit)], [DayCall(second, "second", habit)]);

        result.IsSuccess.Should().BeTrue(result.Error);
        var cards = (result.Value.PendingOperations ?? []).ToList();
        var entries = EntriesOf(cards, habit);
        RoundCodes().Contains(ChangeListCompiler.RecordInTwoChanges, StringComparison.Ordinal).Should()
            .Be(RefusedPair(schedule, first, second), $"{schedule}: {first} then {second}");
        entries.Should().BeLessThanOrEqualTo(HoldsBoth(schedule, first, second) ? 2 : 1,
            $"{schedule}: {first} then {second} holds one entry for one habit and date");
        if (HoldsBoth(schedule, first, second))
        {
            entries.Should().Be(2, "a count habit with the count left keeps both entries");
            foreach (var card in cards)
                await ApprovesAsync(run, card, $"{schedule}: {first} then {second}");
            var written = commands.Names.Where(name => name.EndsWith("Command")).ToList();
            written.Should().Contain("BulkSkipHabitsCommand").And.Contain(first == "unlog" || second == "unlog"
                ? "BulkUnlogHabitsCommand" : "BulkLogHabitsCommand");
            return;
        }
        foreach (var card in cards)
            await ApprovesAsync(run, card, $"{schedule}: {first} then {second} approves whatever card it holds");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_ALogAndASkipOfOneDailyHabitInOneResponseKeepTheFirstEntryOnTheCard(bool plan)
    {
        _changePlan = plan;
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var habit = DayHabit("daily", "Stretch", logged: false);
        pipeline.Habits.Add(habit);

        var result = await RunTurnAsync(run, "Log and skip Stretch", [DayCall("log", "log", habit), DayCall("skip", "skip", habit)]);

        result.IsSuccess.Should().BeTrue(result.Error);
        RoundCodes().Should().Contain(ChangeListCompiler.RecordInTwoChanges).And.Contain("Stretch").And.Contain(Today.ToString("yyyy-MM-dd"));
        if (plan)
        {
            result.Value.PendingOperations.Should().BeNullOrEmpty("a refused change list holds nothing, and the model repairs it");
            return;
        }
        var card = result.Value.PendingOperations.Should().ContainSingle("the log keeps its card").Subject;
        EntriesOf([card], habit).Should().Be(1);
        _pendingOperationStore.GetExecution(_userId, card.Id)!.OperationId.Should().Be("bulk_log_habits");
        await ApprovesAsync(run, card, "the log");
        commands.Names.Should().NotContain("BulkSkipHabitsCommand");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_ASkipThatSelectsByFilterAfterALogByIdIsRefused(bool plan)
    {
        _changePlan = plan;
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var habit = DayHabit("daily", "Stretch", logged: false);
        pipeline.Habits.Add(habit);

        var result = await RunTurnAsync(run, "Log Stretch, then skip it", [DayCall("log", "log", habit)],
            [Call("bulk_skip_habits", "skip", new { filter = new { search = "Stretch" } })]);

        result.IsSuccess.Should().BeTrue(result.Error);
        RoundCodes().Should().Contain(ChangeListCompiler.RecordInTwoChanges);
        EntriesOf(result.Value.PendingOperations ?? [], habit).Should().BeLessThanOrEqualTo(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_ALogOfTwoHabitsAfterASkipOfOneIsRefusedAndTheOtherHabitJoinsWhenSentAgain(bool plan)
    {
        _changePlan = plan;
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var alpha = DayHabit("daily", "Alpha", logged: false);
        var beta = DayHabit("daily", "Beta", logged: false);
        pipeline.Habits.AddRange([alpha, beta]);

        var result = await RunTurnAsync(run, "Skip Alpha and log Alpha and Beta", [DayCall("skip", "skip", alpha)],
            [Call("bulk_log_habits", "both", new { habit_ids = new[] { alpha.Id, beta.Id } })],
            [Call("bulk_log_habits", "beta", new { habit_ids = new[] { beta.Id } })]);

        result.IsSuccess.Should().BeTrue(result.Error);
        RoundCodes().Should().Contain(ChangeListCompiler.RecordInTwoChanges).And.Contain("Alpha");
        var cards = result.Value.PendingOperations.Should().NotBeNullOrEmpty().And.Subject.ToList();
        EntriesOf(cards, alpha).Should().Be(1, "Alpha keeps its skip");
        EntriesOf(cards, beta).Should().Be(1, "Beta joins the preview");
        foreach (var card in cards)
            await ApprovesAsync(run, card, "the card");
        commands.Names.Should().Contain("BulkSkipHabitsCommand").And.Contain("BulkLogHabitsCommand");
    }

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
        RoundCodes().Should().NotContain(ChangeListCompiler.RecordInTwoChanges);
        EntriesOf(result.Value.PendingOperations ?? [], habit).Should().Be(1);
    }

    [Fact]
    public async Task Revision_ADateEditThatPutsTwoEntriesOnOneHabitDayIsInvalidAndTheCardStays()
    {
        var commands = new CommandLog();
        using var pipeline = NewLoggedPipeline(commands);
        var run = BuildOneCallRun(commands, pipeline);
        var habit = DayHabit("daily", "Stretch", logged: false);
        pipeline.Habits.Add(habit);
        var yesterday = Today.AddDays(-1).ToString("yyyy-MM-dd");
        var today = Today.ToString("yyyy-MM-dd");
        var held = await RunTurnAsync(run, "Log Stretch yesterday and skip it today",
            [DayCall("log", "log", habit, yesterday), DayCall("skip", "skip", habit, today)]);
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
