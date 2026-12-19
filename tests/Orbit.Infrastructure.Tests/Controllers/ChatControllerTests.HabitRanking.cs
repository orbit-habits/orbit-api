using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Habits.Queries;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    [Fact]
    public async Task RankingQuery_UsesAuthenticatedOwner_AndPublishesTheBlockPayload()
    {
        var from = new DateOnly(2024, 2, 29);
        GivenRanking("first");

        var result = await Real.QueryHabitRanking(new HabitRankingRequest(from, from.AddMonths(6)), default);

        var response = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<HabitRankingResponse>().Subject;
        await Port<IHabitRankingReader>().Received(1).ReadAsync(Arg.Is<HabitRankingDefinition>(q => q.UserId == UserId
            && q.DateFrom == from && q.DateToExclusive == from.AddMonths(6)), 0, Arg.Any<CancellationToken>());
        ChatResponsePart part = new ChatBlockPart("habitRanking", HabitRankingCardBuilder.Build(response)!);
        var wire = JsonSerializer.SerializeToElement(part, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        wire.GetProperty("type").GetString().Should().Be("block");
        wire.GetProperty("kind").GetString().Should().Be("habitRanking");
        var payload = wire.GetProperty("block").GetProperty("ranking");
        payload.GetProperty("queryId").GetString().Should().Be(response.QueryId);
        payload.GetProperty("queryToken").GetString().Should().Be(response.QueryToken);
        payload.GetProperty("revision").GetString().Should().Be(response.Revision);
        payload.GetProperty("query").GetProperty("dateFrom").GetString().Should().Be("2024-02-29");
        payload.GetProperty("query").GetProperty("scope").GetProperty("includeChildren").GetBoolean().Should().BeTrue();
        payload.GetProperty("rows")[0].GetProperty("completedCount").GetInt32().Should().Be(2);
        payload.GetProperty("totalCount").GetInt32().Should().Be(1);
        payload.GetProperty("isComplete").GetBoolean().Should().BeTrue();
        payload.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RankingPage_UsesClaimAndBoundTokens_AndMapsStaleRevisionToConflict(bool refresh)
    {
        GivenRanking("first", total: 2);
        var first = (HabitRankingResponse)((OkObjectResult)await Real.QueryHabitRanking(
            new HabitRankingRequest(new(2024, 1, 1), new(2024, 2, 1), PageSize: 1), default)).Value!;
        GivenRanking("changed", total: 2);

        var result = await Real.GetHabitRankingPage(first.QueryToken, refresh ? null : first.NextCursor, refresh);

        if (refresh)
            result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<HabitRankingResponse>()
                .Which.Revision.Should().NotBe(first.Revision);
        else
            result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(409);
        await Port<IHabitRankingReader>().Received(2).ReadAsync(Arg.Is<HabitRankingDefinition>(q => q.UserId == UserId),
            Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task RankingRoutes_RequireChatAndHabitScopesForApiKeys(bool chat, bool read, bool allowed)
    {
        List<Claim> claims = [new(ClaimTypes.NameIdentifier, UserId.ToString()), new("auth_method", "api_key")];
        if (chat) claims.Add(new Claim("scope", AgentScopes.ChatInteract));
        if (read) claims.Add(new Claim("scope", AgentScopes.ReadHabits));
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        GivenRanking("first");
        Real.HttpContext.User = _controller.HttpContext.User;

        var query = await Real.QueryHabitRanking(new HabitRankingRequest(new(2024, 1, 1), new(2024, 2, 1)), default);
        var page = await Real.GetHabitRankingPage("unsigned", refresh: true);

        if (allowed)
        {
            query.Should().BeOfType<OkObjectResult>();
            page.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        }
        else
        {
            query.Should().BeOfType<ForbidResult>();
            page.Should().BeOfType<ForbidResult>();
            Port<IHabitRankingReader>().ReceivedCalls().Should().BeEmpty();
        }
    }

    private void GivenRanking(string fingerprint, int total = 1)
    {
        Port<IUserDateService>().GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        Port<IHabitRankingReader>().ReadAsync(Arg.Any<HabitRankingDefinition>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new HabitRankingPage([new(Guid.NewGuid(), "Read", null, null, 2)],
                1, total, fingerprint));
        Port<IHabitRankingTokenService>().Sign(Arg.Any<string>()).Returns(call => call.Arg<string>());
        Port<IHabitRankingTokenService>().TryRead(Arg.Any<string>(), out Arg.Any<string>()).Returns(call =>
        {
            call[1] = call.ArgAt<string>(0);
            return true;
        });
    }
}
