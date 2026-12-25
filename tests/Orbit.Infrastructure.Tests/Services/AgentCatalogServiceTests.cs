using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using ModelContextProtocol.Server;
using Orbit.Application.Chat.Tools;
using Orbit.Application.FeatureFlags;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

public class AgentCatalogServiceTests
{
    private readonly AgentCatalogService _catalogService = new();

    [Fact]
    public void SuggestBreakdown_IsAReadOperationWithReadScope()
    {
        var tool = new Orbit.Application.Chat.Tools.Implementations.SuggestBreakdownTool();
        var catalog = new AgentCatalogService([tool]);

        ((IAiTool)tool).IsReadOnly.Should().BeTrue();
        catalog.GetOperation(tool.Name)!.IsMutation.Should().BeFalse();
        var capability = catalog.GetCapabilityByChatTool(tool.Name)!;
        capability.IsMutation.Should().BeFalse();
        capability.Scope.Should().Be(AgentScopes.ReadHabits);
        capability.ConfirmationRequirement.Should().Be(AgentConfirmationRequirement.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OperationSchemas_AreEvaluatedOnFirstReadAndCachedAcrossCatalogViews(bool listFirst)
    {
        var source = (IAiTool)RuntimeHelpers.GetUninitializedObject(
            typeof(Orbit.Application.Chat.Tools.Implementations.CreateHabitTool));
        var tool = new SchemaCountingTool(source);
        var tools = new List<IAiTool> { tool };
        var catalog = new AgentCatalogService(tools);
        tools.Clear();

        catalog.GetCapabilityByChatTool(tool.Name).Should().NotBeNull();
        catalog.GetCapabilities().Should().NotBeEmpty();
        catalog.GetSurfaces().Should().NotBeEmpty();
        catalog.GetUserDataCatalog().Should().NotBeEmpty();
        tool.SchemaCalls.Should().Be(0, "constructing a catalog or reading metadata must not execute tool schemas");

        var operation = listFirst
            ? catalog.GetOperations().Single(operation => operation.Id == tool.Name)
            : catalog.GetOperation(tool.Name);

        operation.Should().NotBeNull();
        JsonElement.DeepEquals(Orbit.Infrastructure.Tests.AI.ToolSchemaExpansion.Expand(operation!.RequestSchema),
            JsonSerializer.SerializeToElement(source.GetParameterSchema())).Should().BeTrue();
        catalog.GetOperation(tool.Name).Should().BeSameAs(operation);
        catalog.GetOperations().Single(item => item.Id == tool.Name).Should().BeSameAs(operation);
        tool.SchemaCalls.Should().Be(1, "all operation views must share the catalog's schema cache");
    }

    [Theory]
    [InlineData(typeof(Orbit.Application.Chat.Tools.Implementations.SetProactiveAiTool), "set_proactive_ai")]
    [InlineData(typeof(Orbit.Application.Chat.Tools.Implementations.SetProactiveAiPreviousNameTool), "set_proactive_astra")]
    public void ProactiveAiTool_EachNameUsesTheProCapabilityAndAiSettingsScope(Type toolType, string name)
    {
        var tool = (IAiTool)RuntimeHelpers.GetUninitializedObject(toolType);
        var catalog = new AgentCatalogService([tool]);

        tool.Name.Should().Be(name);
        var capability = catalog.GetCapabilityByChatTool(name);
        capability.Should().NotBeNull();
        capability!.Id.Should().Be(AgentCapabilityIds.ProfileProactiveAiWrite);
        catalog.GetCapabilityByMcpTool(name).Should().BeSameAs(capability);
        capability.PlanRequirement.Should().Be("Pro");
        capability.Scope.Should().Be(AgentScopes.WriteAiSettings);
        capability.ControllerActionKeys.Should().Contain(["ProfileController.SetProactiveAi", "ProfileController.SetProactiveAiPreviousPath"]);
        var operation = catalog.GetOperation(name);
        operation.Should().NotBeNull();
        operation!.CapabilityId.Should().Be(capability.Id);
        operation.IsMutation.Should().BeTrue();
        operation.IsAgentExecutable.Should().BeTrue();
    }

    [Theory]
    [InlineData("unlog_habit", AgentRiskClass.Low, AgentConfirmationRequirement.None)]
    [InlineData("bulk_create_habits", AgentRiskClass.Low, AgentConfirmationRequirement.None)]
    [InlineData("bulk_log_habits", AgentRiskClass.Low, AgentConfirmationRequirement.None)]
    [InlineData("bulk_skip_habits", AgentRiskClass.Low, AgentConfirmationRequirement.None)]
    [InlineData("bulk_update_habits", AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation)]
    [InlineData("bulk_update_habit_emojis", AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation)]
    [InlineData("bulk_reschedule_habits", AgentRiskClass.Low, AgentConfirmationRequirement.FreshConfirmation)]
    [InlineData("bulk_delete_habits", AgentRiskClass.Destructive, AgentConfirmationRequirement.FreshConfirmation)]
    [InlineData("delete_habit", AgentRiskClass.Destructive, AgentConfirmationRequirement.FreshConfirmation)]
    public void HabitOperations_ClassifyReversibility(string operationId, AgentRiskClass risk,
        AgentConfirmationRequirement confirmation)
    {
        var tool = typeof(IAiTool).Assembly.GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IAiTool).IsAssignableFrom(type))
            .Select(type => (IAiTool)RuntimeHelpers.GetUninitializedObject(type))
            .Single(tool => tool.Name == operationId);
        var catalog = new AgentCatalogService([tool]);

        var capability = catalog.GetCapabilityByChatTool(operationId)!;
        capability.RiskClass.Should().Be(risk);
        capability.ConfirmationRequirement.Should().Be(risk == AgentRiskClass.Destructive
            ? confirmation : AgentConfirmationRequirement.None);
        catalog.GetCapabilityByMcpTool(operationId).Should().Be(capability);
        var operation = catalog.GetOperation(operationId)!;
        operation.RiskClass.Should().Be(risk);
        operation.ConfirmationRequirement.Should().Be(confirmation);
    }

    [Fact]
    public void SetColorScheme_IsAbsentFromEveryAgentSurface()
    {
        var chatToolNames = typeof(AiToolRegistry).Assembly
            .GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IAiTool).IsAssignableFrom(type))
            .Select(type => ((IAiTool)RuntimeHelpers.GetUninitializedObject(type)).Name);
        var mcpToolNames = typeof(Orbit.Api.Mcp.Tools.HabitTools).Assembly
            .GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name);

        chatToolNames.Should().NotContain("set_color_scheme");
        mcpToolNames.Should().NotContain("set_color_scheme");
        _catalogService.GetCapabilityByChatTool("set_color_scheme").Should().BeNull();
        _catalogService.GetCapabilityByMcpTool("set_color_scheme").Should().BeNull();
        ControllerActionsOf(_catalogService).Should().NotContain("ProfileController.SetColorScheme");
        _catalogService.GetCapability("profile.premium-appearance.write").Should().BeNull();
        _catalogService.GetUserDataCatalog().Single(entry => entry.Id == "profile")
            .Fields.Should().NotContain(field => field.Name == "ColorScheme");
    }

    [Fact]
    public void ControllerActionCrossReferences_CoverAllActionsAndResolveToExistingActions()
    {
        var controllerActionKeys = typeof(Orbit.Api.Controllers.ChatController).Assembly
            .GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type))
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(IsControllerAction)
                .Select(method => $"{type.Name}.{method.Name}"))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        var cataloged = ControllerActionsOf(_catalogService);
        var missing = controllerActionKeys.Except(cataloged, StringComparer.Ordinal).ToList();
        var danglingReferences = cataloged.Except(controllerActionKeys, StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        danglingReferences.Should().BeEmpty("catalog cross-references must name existing controller actions");
        missing.Should().BeEmpty();
    }

    [Fact]
    public void EveryMcpTool_IsMappedToTheCatalog()
    {
        var toolNames = typeof(Orbit.Api.Mcp.Tools.HabitTools).Assembly
            .GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Select(method => method.GetCustomAttribute<McpServerToolAttribute>()?.Name)
                .Where(name => !string.IsNullOrWhiteSpace(name))!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var missing = toolNames
            .Where(toolName => _catalogService.GetCapabilityByMcpTool(toolName!) is null)
            .ToList();

        missing.Should().BeEmpty();
    }

    [Fact]
    public void EveryAgentTool_IsMappedToTheCatalog()
    {
        var toolNames = typeof(AiToolRegistry).Assembly
            .GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IAiTool).IsAssignableFrom(type))
            .Select(type => ((IAiTool)RuntimeHelpers.GetUninitializedObject(type)).Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var missing = toolNames
            .Where(toolName => _catalogService.GetCapabilityByChatTool(toolName) is null)
            .ToList();

        missing.Should().BeEmpty();
    }

    [Fact]
    public void DirectFlowAuthOperations_AreCatalogedAndNotAgentExecutable()
    {
        var operationIds = new[]
        {
            "send_auth_code",
            "verify_auth_code",
            "exchange_google_auth_code",
            "refresh_auth_session",
            "logout_auth_session"
        };

        foreach (var operationId in operationIds)
        {
            var operation = _catalogService.GetOperation(operationId);
            operation.Should().NotBeNull();
            operation!.CapabilityId.Should().Be(Orbit.Domain.Models.AgentCapabilityIds.AuthManage);
            operation.IsAgentExecutable.Should().BeFalse();
        }
    }

    [Fact]
    public void StreakRepair_IsCatalogedAsPersonInitiatedMutationWithoutAgentTool()
    {
        var capability = _catalogService.GetCapability(Orbit.Domain.Models.AgentCapabilityIds.GamificationRepair);

        capability.Should().NotBeNull();
        capability!.IsMutation.Should().BeTrue();
        capability.RiskClass.Should().Be(Orbit.Domain.Models.AgentRiskClass.Low);
        capability.ChatToolNames.Should().BeNullOrEmpty();
        capability.McpToolNames.Should().BeNullOrEmpty();
        capability.ControllerActionKeys.Should().ContainSingle("GamificationController.RepairStreak");
    }

    [Theory]
    [InlineData(AgentCapabilityIds.ProactiveItemsRead, AgentScopes.ReadNotifications, false, "ProactiveAiController.Current")]
    [InlineData(AgentCapabilityIds.ProactiveItemsRead, AgentScopes.ReadNotifications, false, "ProactiveAiController.GetById")]
    [InlineData(AgentCapabilityIds.ProactiveItemsWrite, AgentScopes.WriteNotifications, true, "ProactiveAiController.Opened")]
    [InlineData(AgentCapabilityIds.ProactiveItemsWrite, AgentScopes.WriteNotifications, true, "ProactiveAiController.Acted")]
    public void ProactiveItems_AreCatalogedAsProClientCapabilities(string capabilityId, string scope, bool isMutation, string action)
    {
        var capability = _catalogService.GetCapability(capabilityId);

        capability.Should().NotBeNull();
        capability!.PlanRequirement.Should().Be("Pro");
        capability.Scope.Should().Be(scope);
        capability.IsMutation.Should().Be(isMutation);
        capability.RiskClass.Should().Be(AgentRiskClass.Low);
        capability.ConfirmationRequirement.Should().Be(AgentConfirmationRequirement.None);
        capability.ChatToolNames.Should().BeNullOrEmpty();
        capability.McpToolNames.Should().BeNullOrEmpty();
        capability.ControllerActionKeys.Should().Contain(action);
    }

    [Fact]
    public void RequiredAppSurfaces_ArePresent()
    {
        var surfaceIds = _catalogService.GetSurfaces()
            .Select(surface => surface.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        surfaceIds.Should().Contain([
            "today",
            "calendar-overview",
            "calendar-sync",
            "chat",
            "profile-preferences",
            "ai-settings",
            "notifications",
            "goals",
            "advanced-api",
            "onboarding-auth",
            "progress",
            "gamification",
            "referrals",
            "subscriptions",
            "support",
            "account-lifecycle",
            "sync"
        ]);
    }

    [Fact]
    public void RequiredUserDataCatalogEntries_ArePresent()
    {
        var entryIds = _catalogService.GetUserDataCatalog()
            .Select(entry => entry.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        entryIds.Should().Contain([
            "profile",
            "habits",
            "goals",
            "calendar",
            "notifications",
            "gamification",
            "referrals",
            "subscriptions",
            "support",
            "sync",
            "auth-and-api"
        ]);
    }

    [Fact]
    public void AgentFacingDescriptions_DoNotAdvertiseRetiredColorScheme()
    {
        var described = new List<(string Source, string Text)>();

        foreach (var entry in _catalogService.GetUserDataCatalog())
        {
            described.Add(($"data catalog {entry.Id}", entry.Description));
            described.AddRange(entry.Fields.Select(field => ($"data catalog {entry.Id}.{field.Name}", field.Meaning)));
        }

        described.AddRange(_catalogService.GetCapabilities()
            .Select(capability => ($"capability {capability.Id}", capability.Description)));
        described.AddRange(_catalogService.GetSurfaces()
            .Select(surface => ($"surface {surface.Id}", surface.Description)));
        described.AddRange(ChatToolDescriptions());
        described.AddRange(McpToolDescriptions());

        var aboutTheColorScheme = described
            .Where(pair => pair.Text.Contains("color scheme", StringComparison.OrdinalIgnoreCase)
                || pair.Text.Contains("color-scheme", StringComparison.OrdinalIgnoreCase))
            .ToList();

        aboutTheColorScheme.Should().BeEmpty();
    }

    internal static string[] ControllerActionsOf(AgentCatalogService catalog) =>
        [.. catalog.GetCapabilities().Append(catalog.GetCapability(FeatureFlagActions.CapabilityId)!)
            .Append(catalog.GetCapability(AgentCapabilityIds.FailedTurnsRead)!)
            .SelectMany(capability => capability.ControllerActionKeys ?? [])];

    private static IEnumerable<(string Source, string Text)> ChatToolDescriptions()
    {
        return typeof(AiToolRegistry).Assembly
            .GetTypes()
            .Where(type => type.IsClass && !type.IsAbstract && typeof(IAiTool).IsAssignableFrom(type))
            .Select(type => (IAiTool)RuntimeHelpers.GetUninitializedObject(type))
            .Select(tool => ($"chat tool {tool.Name}", tool.Description));
    }

    private static IEnumerable<(string Source, string Text)> McpToolDescriptions()
    {
        return typeof(Orbit.Api.Mcp.Tools.HabitTools).Assembly
            .GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(method => (
                $"mcp tool {method.GetCustomAttribute<McpServerToolAttribute>()!.Name}",
                method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? string.Empty));
    }

    private sealed class SchemaCountingTool(IAiTool source) : IAiTool
    {
        public int SchemaCalls { get; private set; }
        public string Name => source.Name;
        public string Description => source.Description;

        public object GetParameterSchema()
        {
            SchemaCalls++;
            return source.GetParameterSchema();
        }

        public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
            source.ExecuteAsync(args, userId, ct);
    }

    private static bool IsControllerAction(MethodInfo methodInfo)
    {
        return methodInfo.GetCustomAttribute<NonActionAttribute>() is null &&
               methodInfo.GetCustomAttributes<HttpMethodAttribute>().Any();
    }
}
