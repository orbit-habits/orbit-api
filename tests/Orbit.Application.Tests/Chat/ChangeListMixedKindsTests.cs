using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// A change list with more than one kind holds each record in one change only (thomasluizon/orbit-tickets#2667), and
/// a list that lacks a declared action holds nothing (thomasluizon/orbit-tickets#2708).
/// </summary>
public sealed class ChangeListMixedKindsTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private sealed class FakeTool(string name) : IAiTool
    {
        public string Name => name;
        public string Description => name;
        public object GetParameterSchema() => new { type = "object" };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
    }

    private static readonly AiToolRegistry Registry = new([
        new FakeTool("bulk_delete_habits"), new FakeTool("bulk_update_habits"), new FakeTool("update_habit"),
        new FakeTool("bulk_log_habits"), new FakeTool("bulk_skip_habits"), new FakeTool("bulk_reschedule_habits"),
        new FakeTool("update_goal_progress")]);

    private static ChangeResult Prepared(string changeId, string kind, string field, params Guid[] records) =>
        PreparedTitled(changeId, kind, field, "Water", records);

    private static ChangeResult PreparedTitled(string changeId, string kind, string field, string title, params Guid[] records) => new(changeId,
        new PendingAgentOperation(Guid.NewGuid(), kind, kind, kind, AgentRiskClass.Low,
            AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10),
            Items: [.. records.Select(record => new PendingOperationItem(record.ToString(), record, title,
                [new PendingOperationChange(record, title, field, null, null, "text")], "state"))]),
        null);

    private static Task<ChangeListOutcome> CompileResponseAsync(IReadOnlyList<HeldPreview> earlier, string[] actions,
        params string[] kinds)
    {
        var arguments = JsonSerializer.SerializeToElement(new { request_actions = actions });
        ProposedChange[] changes = [.. kinds.SelectMany((kind, index) =>
            ChangeDeclarations.Read(new AiToolCall(kind, "c" + index, arguments)))];
        IReadOnlyList<ChangeResult> prepared = [.. kinds.Select((kind, index) => Prepared("c" + index, kind,
            kind == "bulk_delete_habits" ? "delete" : "title", Guid.NewGuid()))];
        return new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => earlier);
    }

    [Theory]
    [InlineData("bulk_delete_habits", "edit")]
    [InlineData("bulk_update_habits", "delete")]
    public async Task AResponseThatNamesTwoActionsAndHoldsOneNeverBecomesAPreview(string onlyKind, string missing)
    {
        var outcome = await CompileResponseAsync([], ["delete", "edit"], onlyKind);

        outcome.Previews.Should().BeEmpty();
        var error = outcome.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(ChangeListCompiler.ActionMissing);
        error.Message.Should().StartWith($"request_actions names {missing},");
    }

    [Theory]
    [InlineData(new[] { "edit" }, new[] { "update_goal_progress" })]
    [InlineData(new[] { "log", "edit" }, new[] { "bulk_log_habits", "update_goal_progress" })]
    public async Task AGoalProgressChangeDeclaredAsAnEditIsNotMissing(string[] actions, string[] kinds)
    {
        var outcome = await CompileResponseAsync([], actions, kinds);

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().NotBeEmpty();
    }

    [Fact]
    public async Task AnActionThatAnEarlierPreviewHoldsAndTheOtherActionAreNotMissing()
    {
        var earlier = new HeldPreview("delete_habit", Prepared("e0", "bulk_delete_habits", "delete", Guid.NewGuid()).Preview!);

        var outcome = await CompileResponseAsync([earlier], ["delete", "edit", "other"], "bulk_update_habits");

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().ContainSingle();
    }

    [Theory]
    [InlineData("bulk_reschedule_habits", "edit", true)]
    [InlineData("update_goal_progress", "log", true)]
    [InlineData("manage_account", "delete", true)]
    [InlineData("delete_tag", "delete", true)]
    [InlineData("create_sub_habit", "create", true)]
    [InlineData("bulk_skip_habits", "log", false)]
    [InlineData("bulk_update_habits", "delete", false)]
    public void EachChangeKindHoldsItsAction(string kind, string action, bool holds) =>
        ChangeDeclarations.HoldsAction(kind, action).Should().Be(holds);

    [Fact]
    public void TheSchemaOfAKindHoldsTheDeclaredActionsBeforeTheCompletionFlag()
    {
        var schema = (System.Text.Json.Nodes.JsonObject)ChangeDeclarations.WithListArguments("bulk_delete_habits",
            new { type = "object", properties = new { orbit_write_complete = new { type = "boolean" } } });

        schema["properties"]!.AsObject().Select(property => property.Key).First().Should().Be(ChangeDeclarations.ActionsArgument);
    }

    private static Task<ChangeListOutcome> CompileAsync(params (string Kind, string Field, Guid[] Records)[] changes) =>
        CompileAfterAsync([], changes);

    private static Task<ChangeListOutcome> CompileTitledAsync(string title,
        params (string Kind, string Field, Guid[] Records)[] changes)
    {
        var proposed = changes.Select((change, index) =>
            new ProposedChange("c" + index, change.Kind, JsonSerializer.SerializeToElement(new { }))).ToArray();
        IReadOnlyList<ChangeResult> prepared = [.. changes.Select((change, index) =>
            PreparedTitled("c" + index, change.Kind, change.Field, title, change.Records))];
        return new ChangeListCompiler(Registry).CompileAsync(UserId, proposed, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => []);
    }

    private static Task<ChangeListOutcome> CompileAfterAsync(IReadOnlyList<HeldPreview> earlier,
        params (string Kind, string Field, Guid[] Records)[] changes)
    {
        var proposed = changes.Select((change, index) =>
            new ProposedChange("c" + index, change.Kind, JsonSerializer.SerializeToElement(new { }))).ToArray();
        IReadOnlyList<ChangeResult> prepared = [.. changes.Select((change, index) =>
            Prepared("c" + index, change.Kind, change.Field, change.Records))];
        return new ChangeListCompiler(Registry).CompileAsync(UserId, proposed, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => earlier);
    }

    [Theory]
    [InlineData("bulk_delete_habits", "delete", "bulk_update_habits", "title")]
    [InlineData("bulk_update_habits", "title", "bulk_delete_habits", "delete")]
    [InlineData("bulk_delete_habits", "delete", "bulk_delete_habits", "delete")]
    [InlineData("bulk_update_habits", "title", "update_habit", "title")]
    public async Task ARecordInTwoContradictingChangesHoldsNothing(string firstKind, string firstField,
        string secondKind, string secondField)
    {
        var shared = Guid.NewGuid();

        var outcome = await CompileAsync((firstKind, firstField, new[] { Guid.NewGuid(), shared }),
            (secondKind, secondField, new[] { shared }));

        outcome.Previews.Should().BeEmpty();
        var error = outcome.Errors.Should().ContainSingle().Subject;
        error.Change.Should().Be("c1");
        error.Code.Should().Be(ChangeListCompiler.RecordInTwoChanges);
        error.Candidates.Should().Equal(shared.ToString());
    }

    [Theory]
    [InlineData("Water")]
    [InlineData("Beber água")]
    public async Task ARecordThatOneChangeDeletesTakesNoRescheduleOfAnyOrder(string title)
    {
        var shared = Guid.NewGuid();
        var other = Guid.NewGuid();

        var deleteFirst = await CompileTitledAsync(title,
            ("bulk_delete_habits", "delete", new[] { other, shared }),
            ("bulk_reschedule_habits", "due_date", new[] { shared }));
        var rescheduleFirst = await CompileTitledAsync(title,
            ("bulk_reschedule_habits", "due_date", new[] { shared }),
            ("bulk_delete_habits", "delete", new[] { other, shared }));

        foreach (var outcome in new[] { deleteFirst, rescheduleFirst })
        {
            outcome.Previews.Should().BeEmpty();
            var error = outcome.Errors.Should().ContainSingle().Subject;
            error.Change.Should().Be("c1");
            error.Code.Should().Be(ChangeListCompiler.RecordInTwoChanges);
            error.Candidates.Should().Equal(shared.ToString());
        }
    }

    [Theory]
    [InlineData("Water")]
    [InlineData("Beber água")]
    public async Task ADeleteAndARescheduleOfOtherRecordsStayInTheList(string title)
    {
        var outcome = await CompileTitledAsync(title,
            ("bulk_delete_habits", "delete", new[] { Guid.NewGuid(), Guid.NewGuid() }),
            ("bulk_reschedule_habits", "due_date", new[] { Guid.NewGuid(), Guid.NewGuid() }));

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("update_habit", "title", "bulk_update_habits", "due_time")]
    [InlineData("bulk_update_habits", "title", "bulk_skip_habits", "date")]
    [InlineData("bulk_log_habits", "date", "bulk_skip_habits", "date")]
    public async Task TwoActionsOnOneRecordThatDoNotContradictStayInTheList(string firstKind, string firstField,
        string secondKind, string secondField)
    {
        var shared = Guid.NewGuid();

        var outcome = await CompileAsync((firstKind, firstField, new[] { shared }), (secondKind, secondField, new[] { shared }));

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().HaveCount(2);
    }

    [Fact]
    public async Task ADeleteAndARenameOfOtherRecordsStayInTheList()
    {
        var outcome = await CompileAsync(
            ("bulk_delete_habits", "delete", new[] { Guid.NewGuid(), Guid.NewGuid() }),
            ("bulk_update_habits", "title", new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }));

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().HaveCount(2);
    }

    [Fact]
    public async Task AChangeThatContradictsAPreviewOfAnEarlierRoundHoldsNothing()
    {
        var deleted = Guid.NewGuid();
        var earlier = new HeldPreview("bulk_delete_habits", Prepared("e0", "bulk_delete_habits", "delete", deleted).Preview!);

        var outcome = await CompileAfterAsync([earlier],
            ("bulk_update_habits", "title", new[] { deleted, Guid.NewGuid() }));

        outcome.Previews.Should().BeEmpty();
        var error = outcome.Errors.Should().ContainSingle().Subject;
        error.Change.Should().Be("c0");
        error.Code.Should().Be(ChangeListCompiler.RecordInTwoChanges);
        error.Candidates.Should().Equal(deleted.ToString());
    }

    [Fact]
    public async Task AnEarlierPreviewOfOtherRecordsLeavesTheListAsItIs()
    {
        var earlier = new HeldPreview("delete_habit",
            Prepared("e0", "bulk_delete_habits", "delete", Guid.NewGuid(), Guid.NewGuid()).Preview!);

        var outcome = await CompileAfterAsync([earlier],
            ("bulk_update_habits", "title", new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() }));

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().ContainSingle();
    }
}
