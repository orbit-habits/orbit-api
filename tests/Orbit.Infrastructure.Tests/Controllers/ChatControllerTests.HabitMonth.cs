using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    [Fact]
    public async Task HabitMonthRefresh_UsesDedicatedContractAndAuthenticatedOwner()
    {
        var context = new AgentClientContext(SupportsParts: true, PartKinds: ["habitMonth"]);
        var from = new DateOnly(2026, 4, 1);
        var to = new DateOnly(2026, 4, 30);
        GivenReadTicket("original-token", "get_habit_month", "habitMonth",
            new { date_from = from, date_to = to, language = "pt-BR" });
        var month = new HabitMonthCard(from, to, from, 1, new CalendarMonthResponse([], []), "pt-BR");
        ExecutorReturns(AgentOperationStatus.Succeeded, month);

        var result = await Real.RefreshHabitMonthReadBlock(new("original-token", context), default);

        var response = result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<HabitMonthReadBlockRefreshResponse>().Subject;
        response.Kind.Should().Be("habitMonth");
        response.Block.Should().Be(month with { Read = response.Read });
        response.Read.RefreshToken.Should().Be("refreshed-token");
        var wire = JsonSerializer.SerializeToElement(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        wire.GetProperty("block").GetProperty("calendar").GetProperty("habits").GetArrayLength().Should().Be(0);
        wire.GetProperty("block").GetProperty("dateFrom").GetString().Should().Be("2026-04-01");
        wire.GetProperty("block").TryGetProperty("$type", out _).Should().BeFalse();
        await ExecutorReceived(1, request => request.UserId == UserId && request.OperationId == "get_habit_month"
            && request.AuthMethod == AgentAuthMethod.Jwt);
        typeof(ChatController).GetMethod(nameof(ChatController.RefreshHabitMonthReadBlock))!
            .GetCustomAttributes(typeof(HttpPostAttribute), true).Cast<HttpPostAttribute>()
            .Single().Template.Should().Be("habit-month/refresh");
    }

    [Theory]
    [InlineData("api_key", false, false)]
    [InlineData("api_key", true, false)]
    [InlineData("api_key", false, true)]
    [InlineData("api_key", true, true)]
    [InlineData("oauth", false, false)]
    [InlineData("oauth", true, false)]
    [InlineData("oauth", false, true)]
    [InlineData("oauth", true, true)]
    public async Task HabitMonthRefresh_ScopedCredentialsRequireBothScopesAndForwardRestrictions(string authMethod, bool chat, bool read)
    {
        List<Claim> claims = [new(ClaimTypes.NameIdentifier, UserId.ToString()), new("auth_method", authMethod),
            new("api_key_read_only", "true")];
        if (chat) claims.Add(new("scope", AgentScopes.ChatInteract.ToUpperInvariant()));
        if (read) claims.Add(new("scope", AgentScopes.ReadHabits.ToUpperInvariant()));
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        GivenReadTicket("token", "get_habit_month", "habitMonth", new { });
        ExecutorReturns(AgentOperationStatus.Failed, errorCode: "READ_QUERY_EXPIRED");
        Real.HttpContext.User = _controller.HttpContext.User;

        var result = await Real.RefreshHabitMonthReadBlock(new("token",
            new AgentClientContext(SupportsParts: true, PartKinds: ["habitMonth"])), default);

        if (chat && read)
        {
            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(410);
            var expectedAuth = authMethod == "oauth" ? AgentAuthMethod.OAuth : AgentAuthMethod.ApiKey;
            await ExecutorReceived(1, request => request.AuthMethod == expectedAuth && request.IsReadOnlyCredential
                && request.GrantedScopes!.Contains(AgentScopes.ChatInteract, StringComparer.OrdinalIgnoreCase)
                && request.GrantedScopes!.Contains(AgentScopes.ReadHabits, StringComparer.OrdinalIgnoreCase));
        }
        else
        {
            result.Should().BeOfType<ForbidResult>();
            Port<IAgentOperationExecutor>().ReceivedCalls().Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v1-r2.json")]
    [InlineData("openapi_v2.json")]
    [InlineData("openapi_v2-r2.json")]
    public void HabitMonthRefresh_OpenApiPublishesASeparateTypedResponse(string file)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/Orbit.Api", file));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        schemas.GetProperty("HabitMonthReadBlockRefreshResponse").GetProperty("properties")
            .GetProperty("block").GetProperty("$ref").GetString().Should().Be("#/components/schemas/HabitMonthCard");
        schemas.GetProperty("RefreshHabitMonthReadBlockRequest").GetProperty("properties")
            .TryGetProperty("page", out _).Should().BeFalse();
        foreach (var media in new[] { "application/json", "text/json", "text/plain" })
        {
            document.RootElement.GetProperty("paths").GetProperty("/api/Chat/habit-month/refresh")
                .GetProperty("post").GetProperty("responses").GetProperty("200").GetProperty("content")
                .GetProperty(media).GetProperty("schema").GetProperty("$ref").GetString()
                .Should().Be("#/components/schemas/HabitMonthReadBlockRefreshResponse");
        }
    }
}
