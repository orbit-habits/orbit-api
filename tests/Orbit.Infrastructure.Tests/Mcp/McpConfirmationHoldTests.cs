using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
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

namespace Orbit.Infrastructure.Tests.Mcp;

/// <summary>
/// The MCP surface keeps the confirmation level of the capability, so a delete, a send, an overwrite or a change for
/// every account must declare a fresh confirmation. Each case runs the real executor, policy evaluator and pending store.
/// </summary>
public sealed class McpConfirmationHoldTests : IDisposable
{
    private readonly OrbitDbContext _db;
    private readonly MemoryCache _flagCache = new(new MemoryCacheOptions());
    private readonly PendingAgentOperationStore _store;
    private readonly Guid _userId;
    private readonly ChecklistTemplate _template;
    private readonly Dictionary<string, ProbeTool> _tools;
    private readonly AgentOperationExecutor _executor;

    public McpConfirmationHoldTests()
    {
        _db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseInMemoryDatabase($"McpConfirmationHold_{Guid.NewGuid()}").Options);
        var user = User.Create("Alex", "alex@test.com").Value;
        user.GrantLifetimePro();
        user.GrantAdmin();
        _userId = user.Id;
        _db.Users.Add(user);
        _template = ChecklistTemplate.Create(user.Id, "Morning", ["a"]).Value;
        _db.ChecklistTemplates.Add(_template);
        _db.AppFeatureFlags.Add(AppFeatureFlag.Create("checklist_templates", true, null, "checklist_templates"));
        _db.SaveChanges();

        string[] names =
        [
            "create_checklist_template", "update_checklist_template", "delete_checklist_template",
            "update_notifications", "manage_feature_flags", "send_support_request",
            "bulk_update_habits", "bulk_reschedule_habits", "bulk_update_habit_emojis", "bulk_log_habits", "create_habit"
        ];
        _tools = names.ToDictionary(name => name, name => new ProbeTool(name));
        var registry = new AiToolRegistry(_tools.Values.ToArray());
        var catalog = new AgentCatalogService(registry.GetAll());
        _store = new PendingAgentOperationStore(_db, Options.Create(new AgentPlatformSettings()));
        var stepUp = Substitute.For<IAgentStepUpAuthorizationBridge>();
        stepUp.GetRequiredConfirmationAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AgentConfirmationRequirement?)null);
        var policy = new AgentPolicyEvaluator(_db, catalog, _store, stepUp,
            new FeatureFlagService(_db, _flagCache, Substitute.For<IHostEnvironment>(), new ConfigurationBuilder().Build()));
        var previewer = Substitute.For<IPendingOperationChangePreviewer>();
        previewer.PreviewAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(call => Result.Success(AgentArgumentPreview.Build(call.Arg<string>(), call.Arg<JsonElement>(), null, default)));
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<AgentExecuteOperationResponse>>>(0)(call.ArgAt<CancellationToken>(1)));
        _executor = new AgentOperationExecutor(catalog, policy, Substitute.For<IAgentAuditService>(),
            new AgentTargetOwnershipService(_db), stepUp, registry, previewer, _store, work,
            NullLogger<AgentOperationExecutor>.Instance);
    }

    public void Dispose()
    {
        _flagCache.Dispose();
        _db.Dispose();
    }

    public static TheoryData<string, string> HeldCalls() => new()
    {
        { "delete_checklist_template", """{"template_id":"{template}"}""" },
        { "update_notifications", """{"action":"subscribe_push","endpoint":"https://push.example/x","p256dh":"k","auth":"a"}""" },
        { "manage_feature_flags", """{"action":"enable_for_everyone","key":"new_thing"}""" },
        { "manage_feature_flags", """{"action":"disable_for_everyone","key":"new_thing"}""" },
        { "bulk_update_habits", """{"filter":{"all":true},"updates":{"title":"Same"}}""" },
        { "bulk_reschedule_habits", """{"filter":{"all":true},"due_date":"2026-05-01"}""" },
        { "bulk_update_habit_emojis", """{"filter":{"all":true},"emoji":"🔥","replace_existing":true}""" }
    };

    public static TheoryData<string, string> FreeCalls() => new()
    {
        { "create_checklist_template", """{"name":"Morning","items":["a"]}""" },
        { "update_checklist_template", """{"template_id":"{template}","name":"Evening"}""" },
        { "update_notifications", """{"action":"mark_all_read"}""" },
        { "manage_feature_flags", """{"action":"enable_for_accounts","key":"new_thing","emails":["a@b.co"]}""" },
        { "manage_feature_flags", """{"action":"create","key":"new_thing","description":"x"}""" },
        { "bulk_log_habits", """{"filter":{"all":true},"date":"2026-05-01"}""" }
    };

    private Task<AgentExecuteOperationResponse> RunAsync(string operationId, string arguments, string? token = null) =>
        _executor.ExecuteAsync(new AgentExecuteOperationRequest(_userId, operationId, Parse(arguments.Replace("{template}", _template.Id.ToString())),
            AgentExecutionSurface.Mcp, AgentAuthMethod.Jwt, ConfirmationToken: token));

    [Theory]
    [MemberData(nameof(HeldCalls))]
    public async Task McpCall_WithNoToken_ReturnsAPendingOperationAndRunsNothing(string operationId, string arguments)
    {
        var response = await RunAsync(operationId, arguments);

        response.Operation.Status.Should().Be(AgentOperationStatus.PendingConfirmation, response.Operation.PolicyReason + response.Operation.Summary);
        response.Operation.ConfirmationRequirement.Should().Be(AgentConfirmationRequirement.FreshConfirmation);
        response.PendingOperation.Should().NotBeNull();
        _tools[operationId].Calls.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(HeldCalls))]
    public async Task McpCall_WithTheIssuedToken_RunsOnce(string operationId, string arguments)
    {
        var held = await RunAsync(operationId, arguments);
        var confirmation = _store.Confirm(_userId, held.PendingOperation!.Id);

        var executed = await RunAsync(operationId, arguments, confirmation!.ConfirmationToken);

        executed.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        _tools[operationId].Calls.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(FreeCalls))]
    public async Task McpCall_OfAReversibleAction_StillRunsAtOnce(string operationId, string arguments)
    {
        var response = await RunAsync(operationId, arguments);

        response.Operation.Status.Should().Be(AgentOperationStatus.Succeeded);
        _tools[operationId].Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("delete_checklist_template", AgentCapabilityIds.ChecklistTemplatesWrite)]
    [InlineData("bulk_update_habits", AgentCapabilityIds.HabitsBulkWrite)]
    [InlineData("bulk_reschedule_habits", AgentCapabilityIds.HabitsBulkWrite)]
    [InlineData("bulk_update_habit_emojis", AgentCapabilityIds.HabitsWrite)]
    public async Task McpCall_OfAStricterTool_KeepsTheCapabilityThatTheAppsLabel(string operationId, string capabilityId)
    {
        var response = await RunAsync(operationId, """{"filter":{"all":true}}""");

        response.PendingOperation!.CapabilityId.Should().Be(capabilityId);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private sealed class ProbeTool(string name) : IAiTool
    {
        public int Calls { get; private set; }
        public string Name => name;
        public string Description => name;
        public object GetParameterSchema() => new { type = "object" };

        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ToolResult(true, EntityName: name));
        }
    }
}
