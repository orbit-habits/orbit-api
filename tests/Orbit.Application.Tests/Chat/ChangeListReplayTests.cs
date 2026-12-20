using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The typed change list of the <c>ai_change_plan</c> path (thomasluizon/orbit-tickets#2160), on the real request path
/// with recorded model replies and the real pending operation store.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    /// <summary>The in-memory databases of the real store, alive until the test ends.</summary>
    private readonly List<OrbitDbContext> _changeListDatabases = [];

    /// <summary>
    /// A model response with one call for each of <paramref name="changes"/>. The first call holds the plan title.
    /// </summary>
    private static AiResponse ChangeList(string? title, bool complete,
        params (string Id, string Kind, object Arguments)[] changes) => new()
        {
            ConversationContext = new(),
            ToolCalls = [.. changes.Select((change, index) => new AiToolCall(change.Kind, change.Id,
                WithControls(change.Arguments, index == 0 ? title : null, complete)))]
        };

    private static JsonElement WithControls(object arguments, string? title, bool complete)
    {
        var node = JsonSerializer.SerializeToNode(arguments)!.AsObject();
        node[ChangeDeclarations.PlanTitleArgument] = title;
        node[TerminalWriteDirective.CompleteArgument] = complete;
        return JsonSerializer.SerializeToElement(node);
    }

    private static (string, string, object) DeleteChange(string id, IEnumerable<Habit> habits, bool stated = true) =>
        (id, "bulk_delete_habits", new { habit_ids = habits.Select(habit => habit.Id.ToString()), delete_counts = stated ? OwnCount(habits) : null });

    /// <summary>
    /// The stated delete number of a replay that is not about that number: the number of its own selection for each
    /// title, with the title as the words, which each request of these replays holds. The tests of the number state it apart.
    /// </summary>
    private static object[] OwnCount(IEnumerable<Habit> habits, string? words = null) =>
        [.. habits.GroupBy(habit => habit.Title).Select(titled => new { title = titled.Key, count = titled.Count(), words = words ?? titled.Key })];

    private static (string, string, object) RenameChange(string id, IEnumerable<object> habitIds, string title = RenameTitle) =>
        (id, "bulk_update_habits", new { filter = new { habit_ids = habitIds.Select(item => item.ToString()) }, updates = new { title } });

    private static string DeleteOnlyMessage(string language) => language == "en"
        ? "delete 2 of the Water - 710ml habits and keep the other 4"
        : "exclui 2 dos habitos Water - 710ml e mantem os outros 4";

    private static (string, string, object) ExternalChange(string id, string note) => (id, ExternalTool, new { note });

    private const string ExternalTool = "manage_subscription";

    /// <summary>A write tool with no atomic support, as each external write is.</summary>
    private sealed class ExternalChangeTool : IAiTool
    {
        public string Name => ExternalTool;
        public string Description => "An external change.";
        public object GetParameterSchema() => new
        {
            type = "object",
            properties = new { note = new { type = "string" } },
            required = new[] { "note" }
        };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) => Task.FromResult(new ToolResult(true));
    }

    private sealed record ChangeListRun(Result<ChatResponse> Result, Habit[] Children, Habit Parent,
        List<IReadOnlyList<AiToolCallResult>> ToolResults, List<ChatStreamEvent> Events, PendingAgentOperationStore Store,
        List<AiToolRequest> Requests);

    /// <summary>
    /// One turn over a parent "Water" with six "Water - 710ml" sub-habits, the real pending operation store, the bulk
    /// delete and update tools, the external tool and <paramref name="tools"/>. <paramref name="first"/> is the first model
    /// response and <paramref name="continuations"/> the recorded replies after it. The executor turns down a write whose
    /// habit targets hold an id that is not one of the person's habits.
    /// </summary>
    private async Task<ChangeListRun> RunChangeListAsync(string language,
        Func<Habit[], AiResponse> first, Func<Habit[], AiResponse[]> continuations, Action<PendingAgentOperationStore, Habit[]>? arrange = null,
        string[]? partKinds = null, bool trace = false, List<ChatHistoryMessage>? history = null, string? message = null,
        Func<Habit[], AiBlockAnswer>? blockAnswer = null, bool realPayGate = false, AppError? thenFails = null,
        params IAiTool[] tools)
    {
        var database = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase("ChangeList_" + Guid.NewGuid()).Options);
        _changeListDatabases.Add(database);
        _mediator.Send(Arg.Any<CheckChatCommandQuery>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        if (trace)
            EnableChangePlan(FeatureFlagKeys.AiBlockFirst, FeatureFlagKeys.AiEvalTrace);
        else
            EnableChangePlan(FeatureFlagKeys.AiBlockFirst);
        var user = User.Create("Reader", "reader@example.test").Value;
        user.SetLanguage(language);
        SetupUserAndPayGate(user);
        var store = AnswerFromTheRealStore(database);
        var (parent, children) = SetupSameTitleChildren("Water - 710ml", 6);
        var delete = new BulkDeleteHabitsTool(_mediator, _habitRepo);
        var update = new BulkUpdateHabitsTool(_mediator);
        var external = new ExternalChangeTool();
        IAiTool[] declared = [delete, update, external, .. tools];
        var handler = realPayGate ? CreateHandler(CreateRealPayGate(user), declared) : CreateHandler(declared);
        HoldWritesIn(store, delete, update);
        HoldExternalWritesIn(store);
        DenyUnownedHabitTargets([parent, .. children]);
        arrange?.Invoke(store, children);
        var requests = new List<AiToolRequest>();
        _aiIntentService.SendWithToolsAsync(Arg.Do<AiToolRequest>(requests.Add), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(first(children)));
        var toolResults = new List<IReadOnlyList<AiToolCallResult>>();
        Result<AiResponse>[] replies = [.. continuations(children).Select(reply => Result.Success(reply)),
            .. thenFails is null ? [] : new[] { Result.Failure<AiResponse>(thenFails) }];
        _aiIntentService.ContinueWithToolResultsAsync(Arg.Any<AiConversationContext>(),
                Arg.Do<IReadOnlyList<AiToolCallResult>>(results => toolResults.Add([.. results])),
                Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(replies[0], replies[1..]);
        var events = new List<ChatStreamEvent>();
        var result = await handler.Handle(new ProcessUserChatCommand(UserId, message ?? (language == "en" ? OwnerSplitMessageEn : OwnerSplitMessagePt),
            History: history,
            BlockAnswer: blockAnswer?.Invoke(children),
            EvalTraceRequested: trace,
            ClientContext: new(SupportsParts: true, SupportsMessageAllowance: realPayGate, SupportsPendingOperationChanges: true, PartKinds: partKinds ?? ["choice", "question"], Locale: language),
            StreamSink: item =>
            {
                events.Add(item);
                return Task.CompletedTask;
            }), default);
        return new ChangeListRun(result, children, parent, toolResults, events, store, requests);
    }

    /// <summary>Each external write that the executor holds prepares its row in <paramref name="store"/> with one item.</summary>
    private void HoldExternalWritesIn(PendingAgentOperationStore store) =>
        _operationExecutor.ExecuteAsync(Arg.Is<AgentExecuteOperationRequest>(request => request.OperationId == ExternalTool),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<AgentExecuteOperationRequest>();
                var pending = StoreHeldWrite(store, ExternalTool, request.Arguments.GetRawText(), "external-" + request.Arguments.GetRawText());
                return new AgentExecuteOperationResponse(new AgentOperationResult(ExternalTool, ExternalTool, AgentRiskClass.Low,
                        AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.PendingConfirmation),
                    PendingOperation: pending with
                    {
                        ChangeTargetCount = 1,
                        Items = [new PendingOperationItem("0", null, "Subscription", [], "state")]
                    });
            });

    private static IReadOnlyList<ChangeError> ErrorsOf(AiToolCallResult result) =>
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("errors").Deserialize<ChangeError[]>() ?? [];

    private static AiPlan? FinalPlan(IEnumerable<ChatStreamEvent> events)
    {
        AiPlan? plan = null;
        foreach (var item in events)
        {
            if (item.Type == "plan") plan = item.Plan;
            else if (item.Type == "plan_step" && plan is not null && item.PlanStep is { } step)
                plan = plan with { Steps = [.. plan.Steps.Select(current => current.Id == step.Id ? step : current)] };
        }
        return plan;
    }

    [Fact]
    public async Task ChangeListReplayTests_ADeleteCountWithoutATitleStillLimitsTheSelectedRecords()
    {
        var issued = CaptureIssuedBlocks();
        var run = await RunChangeListAsync("en", habits => ChangeList(null, true,
                ("delete", "bulk_delete_habits", new
                {
                    habit_ids = habits.Select(habit => habit.Id.ToString()),
                    delete_counts = new[] { new { title = "Water - 710ml", count = 2, words = "Delete only two of them" } }
                })),
            _ => [PlainText(), Text("en")], message: "Delete only two of them");

        await ShouldOnlyAskAboutTheSetAsync(run, issued);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_TwoDeletesAndFourRenamesFormOneChangeSetWithSixItemsAndAPlan(string language)
    {
        var title = language == "en" ? "Tidy the Water habits" : "Organizar os hábitos Water";
        var run = await RunChangeListAsync(language,
            children => ChangeList(title, true, DeleteChange("delete", children[4..]),
                RenameChange("rename", children[..4].Select(child => (object)child.Id))),
            _ => [Text(language)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().BeEmpty("a complete list that prepares its previews ends the turn with no second model call");
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.CapabilityId.Should().Be(AccountChangeSet.CapabilityId);
        preview.Items.Should().HaveCount(6);
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "title")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..4].Select(child => child.Id));
        var plan = FinalPlan(run.Events);
        plan.Should().NotBeNull("the server builds the plan from the change list");
        plan!.Title.Should().Be(title);
        plan.Steps.Should().HaveCount(2).And.OnlyContain(step => step.Phase == "approval" && step.PendingOperationId == preview.Id
            && step.Text == "Water - 710ml");
        plan.Steps.Select(step => step.Tool).Should().Equal("bulk_delete_habits", "bulk_update_habits");
        var names = run.Requests.Should().ContainSingle().Subject.ToolDeclarations
            .Select(declaration => JsonSerializer.SerializeToElement(declaration).GetProperty("name").GetString()).ToArray();
        names.Should().NotContain(PlanToolDeclaration.Name).And.NotContain("delete_habit");
        names.Should().Contain("bulk_delete_habits");
    }

    /// <summary>A change is a call of its own, so the chat boundary turns down an unknown record (#2154).</summary>
    private const string UnknownTargetCode = "unknown_reference:bulk_update_habits:habit";

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_OneFailedChangeBesideThreeHoldsNothingAndNamesOnlyThatChange(string language)
    {
        var unknown = Guid.NewGuid();
        var run = await RunChangeListAsync(language,
            children => ChangeList(null, true, DeleteChange("delete", children[4..]),
                RenameChange("rename-a", children[..2].Select(child => (object)child.Id)),
                RenameChange("rename-b", [children[2].Id, children[3].Id], "Water - 1L"),
                RenameChange("rename-c", [unknown], "Water - 2L")),
            _ => [Text(language)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty("the server holds nothing of a list with an error");
        var errors = run.ToolResults.Should().ContainSingle().Subject.Where(result => !result.Success).Select(ErrorsOf)
            .Should().NotBeEmpty().And.Subject.SelectMany(list => list).Distinct().ToArray();
        errors.Should().ContainSingle().Which.Should().Match<ChangeError>(error => error.Change == "rename-c"
            && error.Code == UnknownTargetCode);
        ShouldAskWhichHabits(run);
    }

    /// <summary>
    /// A chat round gets the status <c>Succeeded</c> for a write before approval only when the write changes nothing: the
    /// executor closes the row of a bulk change with no change and returns the no-changes result. A list with that change
    /// first and a failed change second saves nothing and holds nothing, and the error list names the failed change only.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_AWriteWithNoChangeBesideAFailedChangeSavesNothingAndHoldsNothing(string language)
    {
        const string sameTitle = "Water - 710ml";
        var writes = new List<AgentExecuteOperationRequest>();
        var run = await RunChangeListAsync(language,
            children => ChangeList(null, true, RenameChange("no-change", [children[0].Id, children[1].Id], sameTitle),
                RenameChange("unknown", [Guid.NewGuid()])),
            _ => [Text(language)],
            arrange: (_, _) => _operationExecutor.ExecuteAsync(Arg.Is<AgentExecuteOperationRequest>(request =>
                    request.OperationId == "bulk_update_habits" && request.Arguments.GetRawText().Contains(sameTitle)),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<AgentExecuteOperationRequest>();
                    writes.Add(request);
                    return new AgentExecuteOperationResponse(new AgentOperationResult(request.OperationId, request.OperationId,
                        AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation, AgentOperationStatus.Succeeded,
                        Payload: BulkNoChangesOutcome.For(request.OperationId, request.Arguments), Access: "write"));
                }));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        writes.Should().ContainSingle("the change with no change ran first").Which.ConfirmationToken.Should().BeNull();
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        run.Result.Value.Actions.Should().NotContain(action => action.Status == ActionStatus.Success);
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty("the server holds nothing of a list with an error");
        run.ToolResults.Should().ContainSingle().Subject.Where(result => !result.Success).SelectMany(ErrorsOf).Distinct()
            .Should().ContainSingle().Which.Should().Match<ChangeError>(error => error.Change == "unknown"
                && error.Code == UnknownTargetCode);
        ShouldAskWhichHabits(run);
    }

    [Fact]
    public async Task ChangeList_ACaseVariantOfASameTitleKeepsThePlaceOfItsIndexLabel()
    {
        AiResponse DeleteLast(Habit[] children) => ChangeList(null, true, ("delete", "bulk_delete_habits",
            new { request_actions = new[] { "delete" }, same_title_places = new[] { 2 }, habit_ids = new[] { children[5].Id }, delete_counts = OwnCount(children[5..]) }));

        var run = await RunChangeListAsync("en", DeleteLast, children => [DeleteLast(children), Text("en")], message: DeleteOnlyMessage("en"),
            arrange: (_, children) =>
            {
                foreach (var child in children[4..])
                    child.Update(new HabitUpdateParams(child.Schedule, "water - 710ml", null, child.FrequencyUnit,
                        child.FrequencyQuantity, null, false, null)).IsSuccess.Should().BeTrue();
            });

        run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items!.Select(item => item.EntityId)
            .Should().Equal(run.Children[5].Id);
    }

    private static AiResponse SplitList(Habit[] children, int[]? deletePlaces, bool rename = true, int deleteFrom = 4,
        bool nameDeleted = true, int[]? keptPlaces = null, int[]? renamePlaces = null, bool nameRenamed = true)
    {
        string[] actions = ["delete", "edit"];
        var deleted = children.Skip(deleteFrom).Take(2).Select(child => child.Id.ToString()).ToArray();
        var renamed = children.Select(child => child.Id.ToString()).Except(deleted).ToArray();
        (string, string, object) delete = ("delete", "bulk_delete_habits",
            new
            {
                request_actions = actions,
                same_title_places = deletePlaces,
                same_title_kept_places = keptPlaces,
                habit_ids = nameDeleted ? deleted : null,
                delete_counts = OwnCount(children.Skip(deleteFrom).Take(2))
            });
        (string, string, object) update = ("rename", "bulk_update_habits",
            new { request_actions = actions, same_title_places = renamePlaces, filter = nameRenamed ? new { habit_ids = renamed } : null, updates = new { title = RenameTitle } });
        return ChangeList(null, true, rename ? [delete, update] : [delete]);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_ADeleteThatDeclaresPlacesAndNamesNoRecordDeletesTheRecordsAtThosePlaces(string language)
    {
        var run = await RunChangeListAsync(language, children => SplitList(children, [5, 6], nameDeleted: false),
            children => [Text(language)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().BeEmpty("the list needs no repair round");
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "title")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..4].Select(child => child.Id));
    }

    private static async Task AssertDeletesLastTwoAndRenamesFirstFourAsync(Task<ChangeListRun> pending, string language)
    {
        var run = await pending;
        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().BeEmpty("the code computed the records, so the list needs no repair round");
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id), language);
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "title")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..4].Select(child => child.Id), language);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_TheDeclaredPlacesOverrideTheRecordsThatTheModelNamedAtOtherPlaces(string language) =>
        await AssertDeletesLastTwoAndRenamesFirstFourAsync(RunChangeListAsync(language,
            children => SplitList(children, [5, 6], deleteFrom: 0, renamePlaces: [1, 2, 3, 4]),
            _ => [Text(language)]), language);

    [Theory]
    [InlineData("en", false)]
    [InlineData("en", true)]
    [InlineData("pt-BR", false)]
    [InlineData("pt-BR", true)]
    public async Task ChangeList_ADeleteThatDeclaresTheKeptPlacesDeletesTheOtherPlacesOfTheGroup(string language, bool nameKeptAsDeleted) =>
        await AssertDeletesLastTwoAndRenamesFirstFourAsync(RunChangeListAsync(language,
            children => SplitList(children, null, deleteFrom: 0, nameDeleted: nameKeptAsDeleted, keptPlaces: [1, 2, 3, 4],
                renamePlaces: [1, 2, 3, 4], nameRenamed: false),
            _ => [Text(language)]), language);

    [Theory]
    [InlineData("en", ChangeListCompiler.ActionMissing)]
    [InlineData("pt-BR", ChangeListCompiler.ActionMissing)]
    public async Task ChangeList_ADeleteOnlyOrMisplacedListOfAMixedRequestIsRepairedBeforeAnyPreview(string language, string code)
    {
        var run = await RunChangeListAsync(language,
            children => SplitList(children, [5, 6], rename: false),
            children => [SplitList(children, [5, 6]), Text(language)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().ContainSingle().Subject.SelectMany(ErrorsOf).Select(error => error.Code)
            .Should().OnlyContain(error => error == code).And.NotBeEmpty();
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[4..].Select(child => child.Id));
        preview.Items!.Where(item => item.Fields.Any(field => field.Field == "title")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..4].Select(child => child.Id));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_RepairRoundPreparesTheCorrectedList(string language)
    {
        var run = await RunChangeListAsync(language,
            children => ChangeList(null, true, DeleteChange("delete", children[4..]),
                RenameChange("rename", [children[0].Id, OneCharacterOff(children[1].Id), children[2].Id, children[3].Id])),
            children => [ChangeList(null, true, DeleteChange("delete", children[4..]),
                RenameChange("rename", children[..4].Select(child => (object)child.Id))), Text(language)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().ContainSingle("the repaired list is complete and ends the turn");
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.Items.Should().HaveCount(6);
        run.Result.Value.AiMessage.Should().NotBe(NotPreparedFor(language));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task ChangeList_ASecondFailedListEndsTheTurnWithNoPreviewAndSaysSo(string language)
    {
        var failing = (Habit[] children) => ChangeList(null, true, DeleteChange("delete", children[4..]),
            RenameChange("rename", [children[0].Id, OneCharacterOff(children[1].Id)]));
        var run = await RunChangeListAsync(language, failing, children => [failing(children), failing(children), Text(language)]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().HaveCount(2, "the model gets two repair rounds and no fourth call");
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
        ShouldAskWhichHabits(run);
    }

    [Fact]
    public async Task ChangeList_AnExternalChangeGetsItsOwnPreviewAndNeverJoinsTheChangeSet()
    {
        var run = await RunChangeListAsync("en",
            children => ChangeList("Water and plan", true, DeleteChange("delete", children[4..]),
                RenameChange("rename", children[..4].Select(child => (object)child.Id)), ExternalChange("plan", "yearly")),
            _ => [Text("en")]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var previews = run.Result.Value.PendingOperations.Should().HaveCount(2).And.Subject.ToArray();
        var set = previews.Should().ContainSingle(preview => preview.CapabilityId == AccountChangeSet.CapabilityId).Subject;
        var members = AccountChangeSet.Read(run.Store.GetExecution(UserId, set.Id)!.Arguments)!;
        members.Select(member => member.OperationId).Should().BeEquivalentTo(["bulk_delete_habits", "bulk_update_habits"]);
        previews.Should().ContainSingle(preview => preview.CapabilityId == ExternalTool);
    }

    [Fact]
    public async Task ChangeList_AFourthPreviewReturnsTooManyPreviews()
    {
        var run = await RunChangeListAsync("en",
            _ => ChangeList(null, true, ExternalChange("a", "1"), ExternalChange("b", "2"), ExternalChange("c", "3"),
                ExternalChange("d", "4")),
            _ => [Text("en")]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        (await run.Store.GetAwaitingAsync(UserId)).Should().BeEmpty();
        run.ToolResults.Should().ContainSingle().Subject.SelectMany(ErrorsOf).Distinct().Should().ContainSingle()
            .Which.Should().Match<ChangeError>(error => error.Code == ChangeListCompiler.TooManyPreviews && error.Change == "d");
    }

    [Fact]
    public async Task ChangeList_ThreeOlderOpenPreviewsDoNotBlockANewList()
    {
        var run = await RunChangeListAsync("en",
            children => ChangeList(null, true, DeleteChange("delete", children[4..]), ExternalChange("plan", "yearly"),
                ExternalChange("key", "rotate")),
            children => [ChangeList(null, true, DeleteChange("delete", children[4..]), ExternalChange("plan", "yearly"),
                ExternalChange("key", "rotate")), Text("en")],
            arrange: (store, _) =>
            {
                foreach (var index in Enumerable.Range(0, 3))
                    StoreHeldWrite(store, ExternalTool, JsonSerializer.Serialize(new { note = "older " + index }), "older-" + index);
            });

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Result.Value.PendingOperations.Should().HaveCount(3);
        (await run.Store.GetAwaitingAsync(UserId)).Should().HaveCount(6);
    }

    [Theory]
    [InlineData("choice")]
    [InlineData("pickList")]
    public async Task ChangeList_AChangeOnARecordOfTheAskWaitsAndAnIndependentChangeCompiles(string form)
    {
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        AiToolCall Ask(Habit[] children) => form == "choice"
            ? new("ask", "ask", JsonSerializer.SerializeToElement(new
            {
                input = new
                {
                    form = "choice",
                    missing_input = "record_selection",
                    question = "Which Water - 710ml?",
                    about = children[..2].Select(child => child.Id.ToString()),
                    allowFreeText = false
                }
            }))
            : ModelPickList(children[..2], "log_habits");
        var run = await RunChangeListAsync("en", children =>
        {
            var list = ChangeList(null, false, RenameChange("dependent", [children[0].Id]), DeleteChange("independent", children[5..]));
            return list with { ToolCalls = [.. list.ToolCalls!, Ask(children)] };
        }, _ => [Text("en")], partKinds: ["choice", "question", "pickList"], tools: [RealAskTool()]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.ToolResults.Should().BeEmpty("the question ends the reply");
        issued.Should().ContainSingle();
        var preview = run.Result.Value.PendingOperations.Should().ContainSingle().Subject;
        preview.Items!.Select(item => item.EntityId).Should().Equal(run.Children[5].Id);
        _heldPreviews.Values.Should().NotContain(held => held.Request.OperationId == "bulk_update_habits",
            "the dependent change waits for the answer");
    }

    [Fact]
    public async Task ChangeList_AWaitingChangeReturnsWaitsForAnswerToTheModel()
    {
        var run = await RunChangeListAsync("en", children =>
        {
            var list = ChangeList(null, false, RenameChange("dependent", [children[0].Id]), RenameChange("failed", [Guid.NewGuid()]));
            return list with
            {
                ToolCalls = [.. list.ToolCalls!, new AiToolCall("ask", "ask", JsonSerializer.SerializeToElement(new
                {
                    input = new { form = "choice", missing_input = "record_selection", question = "Which?", about = children[..2].Select(child => child.Id.ToString()) }
                }))]
            };
        }, _ => [Text("en")], tools: [RealAskTool()]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var results = run.ToolResults.Should().ContainSingle("a failed sibling change keeps the turn open without issuing the ask").Subject;
        var waiting = ErrorsOf(results.Single(result => result.Id == "dependent")).ToArray();
        waiting.Should().ContainSingle().Which.Should().Match<ChangeError>(error => error.Change == "dependent"
            && error.Code == ChangeListCompiler.WaitsForAnswer && error.Candidates!.Single() == run.Children[0].Id.ToString());
    }

    /// <summary>
    /// A recorded offer turn of <c>create_habit</c> sent as a create change of the change list: the executor gets the same
    /// arguments with the same offer metadata, and the preview holds the same fields with the same provenance and removal.
    /// </summary>
    [Theory]
    [InlineData("repeat-en-r1")]
    [InlineData("repeat-pt-BR-r3")]
    [InlineData("dated-reminder-pt-BR-r2")]
    public async Task ChangeList_AnOfferOnACreateChangeGivesTheSamePreviewAndOfferMetadata(string capture)
    {
        SetupUserAndPayGate();
        EnableComposition();
        var language = capture.Contains("pt-BR") ? "pt-BR" : "en";
        var create = new CreateHabitTool(_userDateService, _mediator);
        var bulk = new BulkCreateHabitsTool(_mediator);
        var recorded = R9fCall(capture, create.Name);
        var oldPath = CreateHandler(create);
        var outcomes = R9fWriteExecutor(create);
        SetupAiResponse(new AiResponse { ToolCalls = [recorded], ConversationContext = TestConversationContext });
        var before = await oldPath.Handle(new(UserId, "Prepare the requested preview.", ClientContext: OfferClient(language)), default);
        EnableChangePlan(FeatureFlagKeys.AiBlockFirst);
        var habit = JsonNode.Parse(recorded.Args.GetRawText())!.AsObject();
        habit.Remove(TerminalWriteDirective.CompleteArgument);
        var changePath = CreateHandler(create, bulk);
        var changeOutcomes = R9fWriteExecutor(create);
        SetupAiResponse(ChangeList(null, true, ("habit", "bulk_create_habits", new { habits = new[] { habit } })));
        var after = await changePath.Handle(new(UserId, "Prepare the requested preview.", ClientContext: OfferClient(language)), default);

        before.IsSuccess.Should().BeTrue(before.Error);
        after.IsSuccess.Should().BeTrue(after.Error);
        var held = outcomes.Should().ContainSingle().Subject;
        var compiled = changeOutcomes.Should().ContainSingle().Subject;
        compiled.Operation.OperationId.Should().Be(held.Operation.OperationId);
        static object Fields(PendingAgentOperation preview) => preview.Items!.Single().Fields.Select(field =>
            new { field.Field, field.NewValue, field.Provenance, Removal = JsonSerializer.Serialize(field.Removal) }).ToArray();
        var expected = before.Value.PendingOperations.Should().ContainSingle().Subject;
        var actual = after.Value.PendingOperations.Should().ContainSingle().Subject;
        Fields(actual).Should().BeEquivalentTo(Fields(expected), options => options.WithStrictOrdering());
        actual.Items!.Single().Fields.Should().Contain(field => field.Provenance == "suggested" && field.Removal != null);
    }

    [Fact]
    public async Task ChangeList_TheEvalTraceRecordsEachChangeWithItsKindAndArguments()
    {
        var run = await RunChangeListAsync("en",
            children => ChangeList(null, true, DeleteChange("delete", children[4..]),
                RenameChange("rename", children[..4].Select(child => (object)child.Id))),
            _ => [Text("en")], trace: true);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var calls = run.Result.Value.EvalTrace!.ToolCalls;
        calls.Select(call => (call.Id, call.Name)).Should().Equal(("delete", "bulk_delete_habits"), ("rename", "bulk_update_habits"));
        calls[0].Arguments.GetProperty("habit_ids").EnumerateArray().Select(id => id.GetString())
            .Should().Equal(run.Children[4..].Select(child => child.Id.ToString()));
        calls[1].Arguments.GetProperty("updates").GetProperty("title").GetString().Should().Be(RenameTitle);
        calls.Should().OnlyContain(call => call.Status == nameof(AgentOperationStatus.PendingConfirmation));
    }

    /// <summary>
    /// A list with an error beside an <c>ask</c> issues no question, so the turn keeps its repair round. The repaired list
    /// prepares its preview and the question of the repair shows beside it.
    /// </summary>
    [Fact]
    public async Task ChangeList_AFailedListBesideAnAskIssuesNoQuestionAndKeepsTheRepairRound()
    {
        var issued = new List<IssuedAiBlock>();
        _blockStore.AddAsync(Arg.Do<IssuedAiBlock>(issued.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        AiResponse WithAsk(AiResponse list, Habit[] children) => list with
        {
            ToolCalls = [.. list.ToolCalls!, new AiToolCall("ask", "ask", JsonSerializer.SerializeToElement(new
            {
                input = new { form = "choice", missing_input = "record_selection", question = "Which?", about = children[..2].Select(child => child.Id.ToString()) }
            }))]
        };
        var run = await RunChangeListAsync("en",
            children => WithAsk(ChangeList(null, false, DeleteChange("delete", children[5..]), RenameChange("rename", [Guid.NewGuid()])), children),
            children => [WithAsk(ChangeList(null, false, DeleteChange("delete", children[5..])), children), Text("en")],
            tools: [RealAskTool()]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var first = run.ToolResults.Should().ContainSingle().Subject;
        first.Single(result => result.Id == "ask").Error.Should().Be(ChangeListCompiler.NotPrepared);
        issued.Should().ContainSingle("only the repair round issues the question");
        run.Result.Value.PendingOperations.Should().ContainSingle().Which.Items!.Select(item => item.EntityId)
            .Should().Equal(run.Children[5].Id);
    }
}
