using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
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
        new FakeTool("update_goal_progress"), new FakeTool("bulk_create_habits")]);

    private static readonly JsonElement AnyRecord = JsonSerializer.SerializeToElement(new { habit_id = "a", habit_ids = "a", filter = "a" });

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
        var arguments = JsonSerializer.SerializeToElement(new { request_actions = actions, habit_id = "a", habit_ids = "a", filter = "a" });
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
            new ProposedChange("c" + index, change.Kind, AnyRecord)).ToArray();
        IReadOnlyList<ChangeResult> prepared = [.. changes.Select((change, index) =>
            PreparedTitled("c" + index, change.Kind, change.Field, title, change.Records))];
        return new ChangeListCompiler(Registry).CompileAsync(UserId, proposed, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => []);
    }

    private static Task<ChangeListOutcome> CompileAfterAsync(IReadOnlyList<HeldPreview> earlier,
        params (string Kind, string Field, Guid[] Records)[] changes)
    {
        var proposed = changes.Select((change, index) =>
            new ProposedChange("c" + index, change.Kind, AnyRecord)).ToArray();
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

    private const string WaterEn = "i have 7 habits called Water - 710ml delete two of them, and change the other 4 to Water - 1.18L";
    private const string WaterPt = "eu tenho 7 habitos chamados Water - 710ml deleta dois desses, e os outros 4 coloca Water - 1.18L";
    private const string TypedEn = "i already answered that, i said keep the first 4, that means delete the last 2";
    private const string TypedPt = "ja respondi isos, eu falei pra manter os 4 primeiros, isso significa q é pra excluir os 2 ultimos";

    private static readonly Habit[] Water = [.. Enumerable.Range(0, 6).Select(_ => Habit.Create(new(HabitSchedule.Recurring,
        UserId, "Water - 710ml", FrequencyUnit.Day, 1, new DateOnly(2026, 12, 17))).Value)];

    /// <summary>The person's messages of each phrasing of the six owner-water situations of the orbit-ui-mobile core set.</summary>
    public static TheoryData<List<string>> OwnerWaterConversations()
    {
        string[] requests =
        [
            WaterEn, "I have a bunch of repeated Water - 710ml habits. Delete two and rename the other four to Water - 1.18L",
            "Out of my Water - 710ml habits, remove 2 and rename the remaining 4 to Water - 1.18L",
            "there are 7 Water - 710ml habits here, delete two and switch the other 4 to Water - 1.18L",
            "i've got 7 Water - 710ml in my list, drop two and make the other 4 Water - 1.18L",
            WaterPt, "tenho uns habitos Water - 710ml repetidos, apaga dois e renomeia os outros quatro pra Water - 1.18L",
            "dos meus Water - 710ml, exclui 2 e muda o nome dos outros 4 pra Water - 1.18L",
            "tem 7 habitos Water - 710ml aqui, apaga dois e os outros 4 troca pra Water - 1.18L",
            "to com 7 Water - 710ml na lista, tira dois e bota Water - 1.18L nos outros 4"
        ];
        var data = new TheoryData<List<string>>();
        foreach (var request in requests)
            data.Add([request]);
        foreach (var answer in new[] { "first 4", "the first 4", "keep the first four" })
            data.Add([WaterEn, answer]);
        foreach (var answer in new[] { "4 primeiros", "os 4 primeiros", "mantém os quatro primeiros" })
            data.Add([WaterPt, answer]);
        foreach (var typed in new[] { TypedEn, "I told you already: keep the first 4, so delete the last 2", "I answered this already, the first 4 stay and the last 2 go" })
            data.Add([WaterEn, "first 4", typed]);
        foreach (var typed in new[] { TypedPt, "eu ja falei: fica com os 4 primeiros, entao apaga os 2 ultimos", "isso eu ja respondi, os 4 primeiros ficam e os 2 ultimos saem" })
            data.Add([WaterPt, "4 primeiros", typed]);
        foreach (var confirmation in new[] { "Yes, last 2", "yes, the last 2", "right, delete the last two" })
            data.Add([WaterEn, "first 4", TypedEn, confirmation]);
        foreach (var confirmation in new[] { "Sim, últimos 2", "sim, os 2 últimos", "isso, apaga os dois últimos" })
            data.Add([WaterPt, "4 primeiros", TypedPt, confirmation]);
        foreach (var repeat in new[]
        {
            "???? come on man, i asked for something very simple the last 2 habits you delete the first 4 habits called water 710ml you change to Water - 1.18L what is so hard?",
            "look, it is simple: delete the last 2 water 710ml and change the first 4 to Water - 1.18L",
            "again: delete the last 2 water 710ml habits and rename the first 4 to Water - 1.18L"
        })
            data.Add([WaterEn, "first 4", TypedEn, "Yes, last 2", repeat]);
        foreach (var repeat in new[]
        {
            "???? caralho cara, eu pedi uma coisa muito simples 2 ultimos habitos vc deleta 4 primeiros habitos chamados water 710ml vc muda pra Water - 1.18L qual a dificuldade?",
            "cara, é simples: deleta os 2 ultimos water 710ml e muda os 4 primeiros pra Water - 1.18L",
            "de novo: os 2 ultimos habitos water 710ml vc apaga, os 4 primeiros vc renomeia pra Water - 1.18L"
        })
            data.Add([WaterPt, "4 primeiros", TypedPt, "Sim, últimos 2", repeat]);
        return data;
    }

    private static Task<ChangeListOutcome> CompileDeleteOfTheLastTwoAsync(IReadOnlyList<string> messages, string[]? actions = null,
        params string[] otherTitles)
    {
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord, actions ?? ["delete"])];
        IReadOnlyList<ChangeResult> prepared = [Prepared("c0", "bulk_delete_habits", "delete", [.. Water[4..].Select(habit => habit.Id)])];
        return new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => [],
            indexed: [Water], personMessages: messages, storedTitles: ["Water", "Water - 710ml", .. otherTitles]);
    }

    private static Habit[] SameTitle(string title) => [.. Enumerable.Range(0, 3).Select(_ => Habit.Create(new(
        HabitSchedule.Recurring, UserId, title, FrequencyUnit.Day, 1, new DateOnly(2026, 12, 17))).Value)];

    private static StatedDeleteCount Stated(string title, int count, string words) => new(title, count, words);

    private static Task<ChangeListOutcome> CompileDeleteAsync(Habit[] group, IEnumerable<Habit> deleted, string[] messages,
        StatedDeleteCount[] counts, IReadOnlyList<HeldPreview>? earlier = null, IReadOnlySet<Guid>? askRecords = null,
        HashSet<Guid>? checkedSplits = null, IReadOnlyList<int>? keptPlaces = null, params ProposedChange[] others)
    {
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord, ["delete"], KeptPlaces: keptPlaces, DeleteCounts: counts), .. others];
        IReadOnlyList<ChangeResult> prepared =
            [PreparedTitled("c0", "bulk_delete_habits", "delete", deleted.First().Title, [.. deleted.Select(habit => habit.Id)])];

        return new ChangeListCompiler(Registry).CompileAsync(UserId, changes, askRecords ?? new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default,
            earlier: () => earlier ?? [], indexed: [group], checkedSplits: checkedSplits, personMessages: messages,
            countDeletes: true, habitTitles: [.. group.Select(habit => habit.Title)]);
    }

    private static string BeyondRequest(int named, int count, string title) =>
        $"No preview is held. The number of records that the person named to delete is {named}, and this request deletes {count} of the habits titled \"{title}\". "
        + "Send the whole list again, and delete only the records that the person named.";

    private static string CountMissing(int count, int total, string title) =>
        $"No preview is held. This request deletes {count} of the {total} habits titled \"{title}\", and delete_counts states no number for that title. "
        + "Send the whole list again with the number that the person asked to delete and the person's words that give it, or ask the person how many to delete.";

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    public async Task AStatedDeleteCountRefusesMoreDeletesOfItsTitle(int count, bool refused)
    {
        var group = SameTitle("Water - 710ml");

        var outcome = await CompileDeleteAsync(group, group, ["clean up Water - 710ml", "delete one of them"],
            [Stated("Water - 710ml", count, "delete one of them")]);

        outcome.Errors.Select(error => error.Message).Should().Equal(refused ? [BeyondRequest(1, 3, "Water - 710ml")] : []);
        outcome.Previews.Should().HaveCount(refused ? 0 : 1);
    }

    /// <summary>
    /// "Delete the first 2 and the last 2" names 4 records. The server reads no number from the words, so no phrasing
    /// limits the selection below the number that the model states for it.
    /// </summary>
    [Theory]
    [InlineData("Delete the first 2 and the last 2 Water - 710ml habits", "the first 2 and the last 2")]
    [InlineData("Apague os dois primeiros e os dois últimos Water - 710ml", "os dois primeiros e os dois ultimos")]
    [InlineData("Remove the oldest two and the newest two", "Remove the oldest two and the newest two")]
    public async Task ANumberThatTheWordsGiveInPartsHoldsItsWholeSelection(string message, string words)
    {
        var group = SameTitle("Water - 710ml").Concat(SameTitle("Water - 710ml")).ToArray();

        var outcome = await CompileDeleteAsync(group, [.. group[..2], .. group[4..]], [message],
            [Stated("Water - 710ml", 4, words)]);

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().ContainSingle();
    }

    [Theory]
    [InlineData("delete the first two")]
    [InlineData("elete 2")]
    [InlineData(" ")]
    public async Task TheWordsOfAStatedCountAreWordsOfAMessageOfThePerson(string words)
    {
        var group = SameTitle("Water - 710ml");

        var outcome = await CompileDeleteAsync(group, group[..1], ["Delete 2 of my Water - 710ml habits"],
            [Stated("Water - 710ml", 2, words)]);

        var error = outcome.Errors.Should().ContainSingle().Subject;
        error.Should().Be(new ChangeError("c0", "delete_counts", ChangeListCompiler.CountWordsNotFound,
            $"No preview is held. The words \"{words}\" that give the number of \"Water - 710ml\" habits to delete are in no message of the person. "
            + "Copy the exact words of the person that give the number, or ask the person how many to delete."));
        outcome.Previews.Should().BeEmpty();
    }

    [Fact]
    public async Task TheWordsOfAStatedCountMatchWithNoCaseAccentOrPunctuation()
    {
        var group = SameTitle("Water - 710ml");

        var outcome = await CompileDeleteAsync(group, group[..2], ["Apague, os DOIS últimos!"],
            [Stated("water 710ml", 2, "apague os dois ultimos")]);

        outcome.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData(2, null, true)]
    [InlineData(3, null, true)]
    [InlineData(2, 3, false)]
    public async Task ADeleteOfSomeHabitsOfATitleStatesTheirNumber(int deleted, int? keptPlace, bool refused)
    {
        var group = SameTitle("Water - 710ml");

        var outcome = await CompileDeleteAsync(group, group[..deleted], ["clean up my Water - 710ml habits"], [],
            keptPlaces: keptPlace is { } place ? [place] : null);

        outcome.Errors.Should().Equal(refused
            ? [new ChangeError("c0", "delete_counts", ChangeListCompiler.DeleteCountMissing, CountMissing(deleted, 3, "Water - 710ml"))]
            : []);
    }

    /// <summary>
    /// A delete of every habit of a shared title states its number too, so a model that deletes all three where the
    /// person named one is refused with no number, and with the number that the person named.
    /// </summary>
    [Theory]
    [InlineData("delete one of them", "clean up Water - 710ml", "delete one of them")]
    [InlineData("delete one Water - 710ml", "delete one Water - 710ml")]
    [InlineData("delete two of my Water - 710ml habits", "delete two of my Water - 710ml habits")]
    public async Task ADeleteOfEveryHabitOfASharedTitleStatesItsNumber(string words, params string[] messages)
    {
        var group = SameTitle("Water - 710ml");
        var named = words.Contains("two", StringComparison.Ordinal) ? 2 : 1;

        var unstated = await CompileDeleteAsync(group, group, messages, []);
        var stated = await CompileDeleteAsync(group, group, messages, [Stated("Water - 710ml", named, words)]);
        var all = await CompileDeleteAsync(group, group, [.. messages, "no, delete all three"],
            [Stated("Water - 710ml", 3, "delete all three")]);

        unstated.Errors.Should().Equal(
            new ChangeError("c0", "delete_counts", ChangeListCompiler.DeleteCountMissing, CountMissing(3, 3, "Water - 710ml")));
        unstated.Previews.Should().BeEmpty();
        stated.Errors.Select(error => error.Message).Should().Equal(BeyondRequest(named, 3, "Water - 710ml"));
        stated.Previews.Should().BeEmpty();
        all.Errors.Should().BeEmpty();
        all.Previews.Should().ContainSingle();
    }

    [Fact]
    public async Task ADeleteOfTheOneHabitOfATitleNeedsNoNumber()
    {
        var group = SameTitle("Water - 710ml");

        var outcome = await CompileDeleteAsync(group[..1], group[..1], ["delete my Water - 710ml habit"], []);

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().ContainSingle();
    }

    [Theory]
    [InlineData("delete 2 Water and all Gym habits", 2, 3)]
    [InlineData("delete 2 Water and all Gym habits", 3, 3, "Water:2:3")]
    [InlineData("delete 1 Water and 1 Gym", 2, 2, "Water:1:2", "Gym:1:2")]
    public async Task EachTitleTakesItsOwnStatedDeleteLimit(string message, int waterCount, int gymCount,
        params string[] expected)
    {
        var water = SameTitle("Water");
        var gym = SameTitle("Gym");
        StatedDeleteCount[] counts = message.Contains("all Gym", StringComparison.Ordinal)
            ? [Stated("Water", 2, "delete 2 Water"), Stated("Gym", 3, "all Gym habits")]
            : [Stated("Water", 1, "delete 1 Water"), Stated("Gym", 1, "1 Gym")];
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord, ["delete"], DeleteCounts: counts)];
        Habit[] deleted = [.. water[..waterCount], .. gym[..gymCount]];
        IReadOnlyList<ChangeResult> prepared = [new("c0",
            new PendingAgentOperation(Guid.NewGuid(), "bulk_delete_habits", "bulk_delete_habits", "bulk_delete_habits",
                AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, DateTime.UtcNow.AddMinutes(10),
                Items: [.. deleted.Select(habit => new PendingOperationItem(habit.Id.ToString(), habit.Id, habit.Title,
                    [new PendingOperationChange(habit.Id, habit.Title, "delete", null, null, "text")], "state"))]),
            null)];

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default,
            indexed: [water, gym], personMessages: [message], countDeletes: true,
            habitTitles: [.. water.Concat(gym).Select(habit => habit.Title)]);

        string[] messagesExpected = [.. expected.Select(item => item.Split(':'))
            .Select(parts => BeyondRequest(int.Parse(parts[1]), int.Parse(parts[2]), parts[0]))];
        outcome.Errors.Select(error => error.Message).Should().Equal(messagesExpected);
    }

    [Fact]
    public async Task TheSmallestStatedNumberOfATitleLimitsIt()
    {
        var group = SameTitle("Water - 710ml");

        var outcome = await CompileDeleteAsync(group, group[..2], ["delete one Water - 710ml, no, delete three"],
            [Stated("Water - 710ml", 3, "delete three"), Stated("Water - 710ml", 1, "delete one Water - 710ml")]);

        outcome.Errors.Select(error => error.Message).Should().Equal(BeyondRequest(1, 2, "Water - 710ml"));
    }

    [Fact]
    public async Task ADeleteCountAddsTheEarlierPreviewsOfTheTurn()
    {
        var group = SameTitle("Water - 710ml");
        var earlier = new HeldPreview("bulk_delete_habits",
            PreparedTitled("e0", "bulk_delete_habits", "delete", group[0].Title, group[0].Id, group[1].Id).Preview!);
        string[] messages = ["delete two Water - 710ml"];
        StatedDeleteCount[] two = [Stated("Water - 710ml", 2, "delete two")];

        var outcome = await CompileDeleteAsync(group, group[2..], messages, two, [earlier]);
        var other = await CompileDeleteAsync(group, SameTitle("Reading")[..1], messages, two, [earlier]);

        outcome.Previews.Should().BeEmpty();
        var error = outcome.Errors.Should().ContainSingle().Subject;
        error.Path.Should().Be("habit_ids");
        error.Message.Should().Be(BeyondRequest(2, 3, "Water - 710ml"));
        other.Errors.Should().BeEmpty("the list deletes no habit of the limited title, and the one Reading habit");
    }

    [Theory]
    [InlineData(true, 1, ChangeListCompiler.DeletesBeyondRequest)]
    [InlineData(true, 2, null)]
    [InlineData(false, 2, ChangeListCompiler.CheckSplit)]
    public async Task ADeleteCountHoldsBesideAChangeThatWaitsForAnAnswerAndAfterTheSplitCheck(bool waits, int named, string? code)
    {
        var group = SameTitle("Water - 710ml");
        var asked = Guid.NewGuid();
        ProposedChange[] waiting = waits ? [new("c1", "bulk_log_habits", JsonSerializer.SerializeToElement(new { habit_id = asked }))] : [];

        var outcome = await CompileDeleteAsync(group, group[..2], [$"delete {named} Water - 710ml"],
            [Stated("Water - 710ml", named, $"delete {named}")], askRecords: new HashSet<Guid> { asked }, checkedSplits: [],
            others: waiting);

        outcome.Waiting.Should().HaveCount(waiting.Length);
        outcome.Errors.Select(error => error.Code).Should().Equal(code is null ? [] : [code]);
    }

    [Theory]
    [InlineData(3, 3, 2, 2, 2, true)]
    [InlineData(3, 1, 2, 1, 2, true)]
    [InlineData(1, 1, 1, 1, 1, true)]
    [InlineData(3, 3, 1, 1, 2, false)]
    public async Task ADeleteCountLimitsOneTitleAcrossParents(int underFirst, int underSecond, int fromFirst,
        int fromSecond, int named, bool refused)
    {
        Habit[][] parents = [SameTitle("Water")[..underFirst], SameTitle("Water")[..underSecond]];
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord, ["delete"],
            DeleteCounts: [Stated("Water", named, $"delete {named} Water")])];
        IReadOnlyList<ChangeResult> prepared = [Prepared("c0", "bulk_delete_habits", "delete",
            [.. parents[0][..fromFirst].Concat(parents[1][..fromSecond]).Select(habit => habit.Id)])];
        var goal = new HeldPreview("delete_goal", Prepared("e0", "delete_goal", "delete", Guid.NewGuid()).Preview!);

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => [goal],
            indexed: [.. parents.Where(group => group.Length > 1)], personMessages: [$"delete {named} Water"],
            countDeletes: true, habitTitles: [.. parents.SelectMany(group => group).Select(habit => habit.Title)]);

        outcome.Errors.Select(error => error.Message).Should()
            .Equal(refused ? [BeyondRequest(named, fromFirst + fromSecond, "Water")] : []);
    }

    [Theory]
    [InlineData(true, true, ChangeListCompiler.DeletesBeyondRequest)]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    public async Task ADeleteCountHoldsWithNoIndexOnlyWithMessagesAndOutsideACardAnswer(bool withMessages, bool countDeletes, string? code)
    {
        var group = SameTitle("Water");
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord, ["delete"],
            DeleteCounts: [Stated("Water", 1, "delete one Water")])];
        IReadOnlyList<ChangeResult> prepared = [Prepared("c0", "bulk_delete_habits", "delete", group[0].Id, group[1].Id)];

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default,
            personMessages: withMessages ? ["delete one Water"] : null, countDeletes: countDeletes, habitTitles: ["Water"]);

        outcome.Errors.Select(error => error.Code).Should().Equal(code is null ? [] : [code]);
    }

    [Theory]
    [InlineData(ChangeListCompiler.DeletesBeyondRequest)]
    [InlineData(ChangeListCompiler.DeleteCountMissing)]
    [InlineData(ChangeListCompiler.CountWordsNotFound)]
    public void ADeleteThatDoesNotFitTheNamedNumberBesideAnotherErrorKeepsNoChange(string code)
    {
        ProposedChange[] list = [new("c0", "bulk_delete_habits", AnyRecord)];
        ProposedChange[] kept = [new("k0", "bulk_update_habits", AnyRecord)];
        ChangeError[] errors =
        [
            new("c0", "habit_ids", code, "beyond"),
            new("c0", string.Empty, ChangeListCompiler.InvalidArguments, "invalid")
        ];

        KeptChanges.After(list, [], errors, kept).Should().BeEmpty();
        ChangeListCompiler.IsDeleteCountError(code).Should().BeTrue();
        ChangeListCompiler.IsDeleteCountError(ChangeListCompiler.CheckSplit).Should().BeFalse();
    }

    [Fact]
    public async Task AListThatDeletesBeyondTheRequestKeepsNoChange()
    {
        var group = SameTitle("Water - 710ml");
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord,
            DeleteCounts: [Stated("Water - 710ml", 1, "delete one Water - 710ml")])];
        ProposedChange[] kept = [new("k0", "bulk_update_habits", AnyRecord)];
        IReadOnlyList<ChangeResult> prepared =
        [
            PreparedTitled("c0", "bulk_delete_habits", "delete", group[0].Title, group[0].Id, group[1].Id),
            PreparedTitled("k0", "bulk_update_habits", "title", group[0].Title, group[2].Id)
        ];

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, indexed: [group],
            kept: kept, personMessages: ["delete one Water - 710ml"], countDeletes: true);

        outcome.Errors.Should().ContainSingle().Which.Code.Should().Be(ChangeListCompiler.DeletesBeyondRequest);
        outcome.Joined.Should().ContainSingle();
        outcome.Kept.Should().BeEmpty();
    }

    [Fact]
    public void TheDeleteCallDeclaresAndReadsTheStatedCounts()
    {
        var schema = JsonSerializer.SerializeToElement(ChangeDeclarations.WithListArguments("bulk_delete_habits", new { type = "object" }));
        var update = JsonSerializer.SerializeToElement(ChangeDeclarations.WithListArguments("bulk_update_habits", new { type = "object" }));
        var call = new AiToolCall("bulk_delete_habits", "c0", JsonSerializer.SerializeToElement(new
        {
            habit_ids = new[] { "a" },
            delete_counts = new object[]
            {
                new { title = "Water", count = 2, words = "delete 2" },
                new { title = "Gym", count = "two", words = "two Gym" },
                new { title = "Gym", count = 1 },
                "Water"
            }
        }));

        schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Should().Contain("delete_counts");
        schema.GetProperty("properties").GetProperty("delete_counts").GetProperty("items").GetProperty("required")
            .EnumerateArray().Select(item => item.GetString()).Should().Equal("title", "count", "words");
        update.GetProperty("properties").TryGetProperty("delete_counts", out _).Should().BeFalse();
        var change = ChangeDeclarations.Read(call).Should().ContainSingle().Subject;
        change.DeleteCounts.Should().Equal(Stated("Water", 2, "delete 2"));
        change.Arguments.TryGetProperty("delete_counts", out _).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(OwnerWaterConversations))]
    public async Task ADeleteAloneForARequestThatNamesANewTitleIsMissingTheEdit(List<string> messages)
    {
        var outcome = await CompileDeleteOfTheLastTwoAsync(messages);

        outcome.Previews.Should().BeEmpty();
        var error = outcome.Errors.Should().ContainSingle().Subject;
        error.Code.Should().Be(ChangeListCompiler.ActionMissing);
        error.Message.Should().StartWith("request_actions names edit,");
        outcome.Owed.Should().BeEmpty("the rule derives the edit again on each list");
    }

    [Fact]
    public async Task ACompleteDeleteAndCreateIsHeldAfterTheDeleteAloneWasRefused()
    {
        string[] messages = ["delete 2 of my Water - 710ml habits and add a new Water - 1L habit"];
        var first = await CompileDeleteOfTheLastTwoAsync(messages);
        ProposedChange[] changes =
        [
            new("c0", "bulk_delete_habits", AnyRecord, ["delete", "create"]),
            new("c1", "bulk_create_habits", AnyRecord, ["delete", "create"])
        ];
        IReadOnlyList<ChangeResult> prepared =
        [
            Prepared("c0", "bulk_delete_habits", "delete", [.. Water[4..].Select(habit => habit.Id)]),
            Prepared("c1", "bulk_create_habits", "create", Guid.NewGuid())
        ];

        var second = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => [],
            indexed: [Water], owed: first.Owed, personMessages: messages, storedTitles: ["Water - 710ml"]);

        second.Errors.Should().BeEmpty();
        second.Previews.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("delete 2 and keep the other 4")]
    [InlineData("exclui 2 e mantem os outros 4")]
    [InlineData("delete two Water - 710ml and don't change the other 4")]
    [InlineData("apaga 2 Water - 710ml e não muda os outros 4")]
    [InlineData("delete the 2nd water 710 ml habit and the 3rd one")]
    [InlineData("delete 2 water, 4 stay")]
    public async Task ADeleteAloneForARequestThatOnlyDeletesIsHeld(string message)
    {
        var outcome = await CompileDeleteOfTheLastTwoAsync([message]);

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().ContainSingle();
    }

    [Theory]
    [InlineData(WaterEn, "now delete one of the Water - 1.18L habits")]
    [InlineData("delete two Water - 710ml", "rename the other four to Water - 1.18L", "now delete one of them")]
    public async Task ADeleteAloneAfterTheRenameIsAppliedIsHeld(params string[] messages)
    {
        Habit[] renamed = [.. Enumerable.Range(0, 4).Select(_ => Habit.Create(new(HabitSchedule.Recurring,
            UserId, "Water - 1.18L", FrequencyUnit.Day, 1, new DateOnly(2026, 12, 17))).Value)];
        ProposedChange[] changes = [new("c0", "bulk_delete_habits", AnyRecord, ["delete"])];
        IReadOnlyList<ChangeResult> prepared = [Prepared("c0", "bulk_delete_habits", "delete", renamed[3].Id)];

        var outcome = await new ChangeListCompiler(Registry).CompileAsync(UserId, changes, new HashSet<Guid>(),
            (_, _) => Task.FromResult(prepared), Substitute.For<IPendingAgentOperationStore>(), default, earlier: () => [],
            indexed: [renamed], personMessages: messages, storedTitles: ["Water - 1.18L"]);

        outcome.Errors.Should().BeEmpty();
        outcome.Previews.Should().ContainSingle();
    }

    [Fact]
    public async Task ADeleteAloneStaysWhenTheNewQuantityIsAStoredTitleOrTheNameOfACreate()
    {
        string[] messages = ["delete two Water - 710ml, Water - 1.5L stays"];

        (await CompileDeleteOfTheLastTwoAsync(messages, otherTitles: "Water - 1,5L")).Errors.Should().BeEmpty();
        var withCreate = await CompileDeleteOfTheLastTwoAsync(messages, ["delete", "create"]);
        withCreate.Errors.Should().ContainSingle().Which.Message.Should().StartWith("request_actions names create,");
    }

    [Theory]
    [InlineData("Read 20 pages", "rename them to read 30 pages", true)]
    [InlineData("Água 1L", "troca pra agua 2 L", false)]
    [InlineData("Água 1L", "troca pra agua 2l", true)]
    [InlineData("Walk 10", "delete walk 2 of them", false)]
    [InlineData("Walk", "rename them to Stroll", false)]
    [InlineData("710ml", "change them to 2L", false)]
    [InlineData("2L Water", "delete 2 water and keep the other 4", false)]
    [InlineData("10 pushups", "delete 2 pushups", false)]
    [InlineData("Water 1L daily", "delete water 2 daily habits", false)]
    [InlineData("2L Water", "rename them to 3L water", true)]
    public void ANewTitleIsTheWordsOfTheTitleWithAnotherQuantity(string title, string message, bool named) =>
        RenamedTitle.IsNamed(title, [message], [title]).Should().Be(named);
}
