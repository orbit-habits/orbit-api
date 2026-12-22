using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>
/// The change set runs one command for each kind: the members of one array tool join into one member with the records of all.
/// The first group of tests reads <c>JoinMembersOfOneKind</c> itself. The second group runs an approved change set through the real
/// executor, the real pending store and the real policy, and counts the commands that reach the tools.
/// </summary>
public sealed class AccountChangeSetOneKindTests
{
    private const int Records = 80;
    private static readonly Guid UserId = Guid.NewGuid();

    private static AgentOperationExecutor.OperationExecutionContext Member(string tool, object arguments)
    {
        var json = JsonSerializer.SerializeToElement(arguments);
        var operation = new AgentOperation(tool, tool, tool, "capability", AgentRiskClass.Low, AgentConfirmationRequirement.None,
            true, true, default, default);
        var capability = new AgentCapability("capability", "capability", "capability", "chat", "scope", AgentRiskClass.Low,
            IsMutation: true, IsPhaseOneReadOnly: false, AgentConfirmationRequirement.None);
        return new(new AgentExecuteOperationRequest(UserId, tool, json, AgentExecutionSurface.Chat, AgentAuthMethod.Jwt),
            operation, capability, json, "summary", null);
    }

    private static object Tag(int index) => new { items = new[] { new { name = $"Tag {index}", color = "#336699" } } };

    private static Guid TagId(int index) => new(index + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]);

    private static object Rename(int index, string name) => new { items = new[] { new { tag_id = TagId(index), name } } };

    private static int RecordsOf(AgentOperationExecutor.OperationExecutionContext member) => member.Arguments.GetProperty("items").GetArrayLength();

    [Fact]
    public void JoinMembersOfOneKind_EightyMembersOfOneKind_BecomeOneMemberWithEightyRecords()
    {
        var members = Enumerable.Range(0, Records).Select(index => Member("create_tag", Tag(index))).ToArray();

        var joined = AgentOperationExecutor.JoinMembersOfOneKind(members);

        var single = joined.Should().ContainSingle().Subject;
        single.Operation.Id.Should().Be("create_tag");
        RecordsOf(single).Should().Be(Records);
        var expectedJoined = JsonSerializer.Serialize(new
        {
            items = Enumerable.Range(0, Records).Select(index => new { name = $"Tag {index}", color = "#336699" })
        });
        single.Arguments.GetRawText().Should().Be(expectedJoined);
        single.Request.Arguments.GetRawText().Should().Be(expectedJoined, "the request that runs holds the joined records");
    }

    [Fact]
    public void JoinMembersOfOneKind_TwoKinds_BecomeTwoMembersInTheOrderOfTheirFirstMember()
    {
        var members = Enumerable.Range(0, Records).Select(index => index % 2 == 0
            ? Member("create_tag", Tag(index)) : Member("update_tag", Rename(index, $"Name {index}"))).ToArray();

        var joined = AgentOperationExecutor.JoinMembersOfOneKind(members);

        joined.Select(member => member.Operation.Id).Should().Equal("create_tag", "update_tag");
        joined.Select(RecordsOf).Should().Equal(Records / 2, Records / 2);
    }

    [Fact]
    public void JoinMembersOfOneKind_AMemberThatCannotJoin_StaysApartAndKeepsItsOwnRecords()
    {
        var members = Enumerable.Range(0, Records).Select(index => Member("update_tag", Rename(index, $"Name {index}"))).ToList();
        var conflict = Member("update_tag", Rename(7, "Another name for the same tag"));
        members.Insert(10, conflict);

        var joined = AgentOperationExecutor.JoinMembersOfOneKind(members);

        joined.Should().HaveCount(2);
        joined[0].Arguments.GetProperty("items").GetArrayLength().Should().Be(Records);
        joined[1].Should().BeSameAs(conflict, "the member that cannot join runs as it was held");
        RecordsOf(joined[1]).Should().Be(1);
    }

    [Fact]
    public void JoinMembersOfOneKind_MembersWithNoArrayForm_StayAsTheyAre()
    {
        var members = new[] { Member("send_support_request", new { subject = "One" }), Member("send_support_request", new { subject = "Two" }) };

        AgentOperationExecutor.JoinMembersOfOneKind(members).Should().Equal(members);
    }

    private sealed class RecordingTool(string name) : IAiTool, ITransactionalAiTool
    {
        public string Name => name;
        public string Description => name;
        public List<JsonElement> Received { get; } = [];
        public object GetParameterSchema() => new { type = "object", properties = new { items = new { type = "array", items = new { type = "object" } } } };
        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
        {
            Received.Add(args.Clone());
            return Task.FromResult(new ToolResult(true));
        }
    }

    /// <summary>Holds each member as its own pending operation, as an older turn did, then approves them as one change set.</summary>
    private static async Task<(AgentExecuteOperationResponse Result, IReadOnlyList<RecordingTool> Tools)> ApproveAsync(
        IReadOnlyList<(string Tool, object Arguments)> held, params string[] toolNames)
    {
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = User.Create("Alex", "alex@example.com").Value;
        db.Users.Add(user);
        for (var index = 0; index < Records; index++)
        {
            var tag = Orbit.Domain.Entities.Tag.Create(user.Id, $"Old {index}", "#336699").Value;
            db.Entry(tag).Property(entity => entity.Id).CurrentValue = TagId(index);
            db.Add(tag);
        }
        db.SaveChanges();
        var tools = toolNames.Select(name => new RecordingTool(name)).ToArray();
        var registry = new AiToolRegistry(tools);
        var catalog = new AgentCatalogService(registry.GetAll());
        var store = new PendingAgentOperationStore(db, Options.Create(new AgentPlatformSettings()));
        var bridge = Substitute.For<IAgentStepUpAuthorizationBridge>();
        bridge.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((AgentConfirmationRequirement?)null);
        var ownership = Substitute.For<IAgentTargetOwnershipService>();
        ownership.GetDenialReasonAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 3));
        var previewer = new PendingOperationChangePreviewer(Substitute.For<IGenericRepository<Habit>>(),
            Substitute.For<IGenericRepository<Goal>>(), new GenericRepository<Orbit.Domain.Entities.Tag>(db), dates, registry);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var executor = new AgentOperationExecutor(catalog,
            new AgentPolicyEvaluator(db, catalog, store, bridge, new FeatureFlagService(db, cache, Substitute.For<IHostEnvironment>(), new ConfigurationBuilder().Build())),
            Substitute.For<IAgentAuditService>(), ownership, bridge, registry, previewer, store,
            new UnitOfWork(db, new DatabaseConnectionSettings()), NullLogger<AgentOperationExecutor>.Instance);
        var members = new List<PendingAgentOperationExecution>();
        foreach (var (tool, arguments) in held)
        {
            var response = await executor.ExecuteAsync(new(user.Id, tool, JsonSerializer.SerializeToElement(arguments),
                AgentExecutionSurface.Chat, AgentAuthMethod.Jwt));
            response.Operation.Status.Should().Be(AgentOperationStatus.PendingConfirmation, response.Operation.PolicyReason);
            members.Add(store.GetExecution(user.Id, response.PendingOperation!.Id)!);
        }
        var combinedArgs = AccountChangeSet.BuildArguments(members);
        var combinedPreview = (await previewer.PreviewAsync(user.Id, AccountChangeSet.OperationName, combinedArgs)).Value!;
        var fingerprint = AgentOperationFingerprint.Compute(AccountChangeSet.OperationName, combinedArgs.GetRawText());
        var pending = store.Create(user.Id, catalog.GetCapability(AccountChangeSet.CapabilityId)!,
            AccountChangeSet.OperationName, combinedArgs.GetRawText(), "Review", fingerprint, AgentExecutionSurface.Chat);
        store.Revise(user.Id, pending.Id, fingerprint, combinedArgs.GetRawText(), fingerprint, combinedPreview.PreviewFingerprint!);
        var confirmation = store.Confirm(user.Id, pending.Id)!;

        var result = await executor.ExecuteAsync(new(user.Id, AccountChangeSet.OperationName, combinedArgs,
            AgentExecutionSurface.Chat, AgentAuthMethod.Jwt, ConfirmationToken: confirmation.ConfirmationToken));
        return (result, tools);
    }

    private static int Written(RecordingTool tool) => tool.Received.Sum(call => call.GetProperty("items").GetArrayLength());

    [Fact]
    public async Task ChangeSet_EightyHeldMembersOfOneKind_RunsOneCommandWithEightyRecords()
    {
        var held = Enumerable.Range(0, Records).Select(index => ("create_tag", Tag(index))).ToList();

        var (result, tools) = await ApproveAsync(held, "create_tag");

        result.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, result.Operation.PolicyReason);
        tools.Single().Received.Should().ContainSingle("80 members of one kind run one command");
        Written(tools.Single()).Should().Be(Records);
    }

    [Fact]
    public async Task ChangeSet_TwoKinds_RunsTwoCommands()
    {
        var held = Enumerable.Range(0, Records).Select(index => index % 2 == 0
            ? ("create_tag", Tag(index)) : ("update_tag", Rename(index, $"Name {index}"))).ToList();

        var (result, tools) = await ApproveAsync(held, "create_tag", "update_tag");

        result.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, result.Operation.PolicyReason);
        tools.Select(tool => tool.Received.Count).Should().Equal(1, 1);
        tools.Select(Written).Should().Equal(Records / 2, Records / 2);
    }

    [Fact]
    public async Task ChangeSet_AMemberThatCannotJoin_StillRuns()
    {
        var held = new List<(string, object)> { ("update_tag", Rename(1, "First")), ("update_tag", Rename(2, "Second")),
            ("update_tag", Rename(1, "A different name for the first tag")) };

        var (result, tools) = await ApproveAsync(held, "update_tag", "create_tag");

        result.Operation.Status.Should().Be(AgentOperationStatus.Succeeded, result.Operation.PolicyReason);
        var calls = tools.Single(tool => tool.Name == "update_tag").Received;
        calls.Should().HaveCount(2, "the joined member and the member that cannot join");
        calls.Select(call => call.GetProperty("items").GetArrayLength()).Should().Equal(2, 1);
        calls[1].GetProperty("items")[0].GetProperty("name").GetString().Should().Be("A different name for the first tag");
    }

    [Fact]
    public async Task ChangeSet_WithMoreMembersThanWriteTools_IsTooLargeAndRunsNothing()
    {
        var held = new List<(string, object)> { ("update_tag", Rename(1, "A")), ("update_tag", Rename(1, "B")), ("update_tag", Rename(1, "C")) };

        var (result, tools) = await ApproveAsync(held, "update_tag");

        result.Operation.Status.Should().Be(AgentOperationStatus.Failed);
        result.Operation.PolicyReason.Should().Be("change_set_too_large");
        tools.Single().Received.Should().BeEmpty("a change set that is too large runs no member");
    }
}
