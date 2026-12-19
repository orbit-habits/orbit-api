using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    private static HabitSuggestionDraft SuggestionDraft() => new(Guid.NewGuid(), "📖", "Read", "Habit", FrequencyUnit.Day,
        1, [], new(2026, 10, 26), new(22, 0), new(22, 15), null, [], "A quiet pause before bed.");

    [Fact]
    public async Task HabitSuggestionRefine_ReturnsOnlyDraftAndUsesAuthenticatedOwner()
    {
        var draft = SuggestionDraft();
        var refined = draft with { DueTime = new(22, 30), DueEndTime = new(22, 45) };
        GivenDraft(refined);
        var result = await Real.RefineHabitSuggestion(new(draft, "weekdays at 22:30", "en"), default);
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(refined);
        await Port<IHabitDraftGenerator>().Received(1).GenerateAsync(Arg.Is<HabitSuggestionRequest>(request =>
            request.UserId == UserId && request.Original == draft && request.Instruction == "weekdays at 22:30"),
            Arg.Any<CancellationToken>());
    }

    private void GivenDraft(HabitSuggestionDraft draft) =>
        Port<IHabitDraftGenerator>().GenerateAsync(Arg.Any<HabitSuggestionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyList<HabitSuggestionDraft>>([draft]));

    [Theory]
    [InlineData("api_key", false)]
    [InlineData("api_key", true)]
    [InlineData("oauth", false)]
    [InlineData("oauth", true)]
    public async Task HabitSuggestions_ScopedCredentialsRequireHabitsAndGoals(string authMethod, bool goalsScope)
    {
        List<Claim> claims = [new(ClaimTypes.NameIdentifier, UserId.ToString()), new("auth_method", authMethod),
            new("scope", AgentScopes.ChatInteract), new("scope", AgentScopes.ReadHabits)];
        if (goalsScope) claims.Add(new("scope", AgentScopes.ReadGoals));
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        var draft = SuggestionDraft();
        GivenDraft(draft);
        ExecutorReturns(AgentOperationStatus.PendingConfirmation);
        Real.HttpContext.User = _controller.HttpContext.User;

        var refine = await Real.RefineHabitSuggestion(new(draft, "make it easier"), default);
        var preview = await Real.PreviewHabitSuggestion(new(draft), default);

        if (goalsScope)
        {
            refine.Should().BeOfType<OkObjectResult>();
            preview.Should().BeOfType<OkObjectResult>();
            await ExecutorReceived(1, request => request.UserId == UserId && request.PreviewOnly
                && request.GrantedScopes!.Contains(AgentScopes.ReadGoals));
        }
        else
        {
            refine.Should().BeOfType<ForbidResult>();
            preview.Should().BeOfType<ForbidResult>();
            Port<IHabitDraftGenerator>().ReceivedCalls().Should().BeEmpty();
            Port<IAgentOperationExecutor>().ReceivedCalls().Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("openapi.json")]
    [InlineData("openapi_v1-r2.json")]
    [InlineData("openapi_v2.json")]
    [InlineData("openapi_v2-r2.json")]
    public void HabitSuggestionContract_IsPublishedInEverySupportedStream(string artifact)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/Orbit.Api"));
        var json = File.ReadAllText(Path.Combine(root, artifact));
        json.Should().Contain("/api/Chat/habit-suggestions/refine").And.Contain("/api/Chat/habit-suggestions/preview");
        json.Should().Contain("/api/Chat/habit-suggestions/preview-all").And.Contain("PreviewAllHabitSuggestionsRequest").And.Contain("draftIndex");
        json.Should().Contain("HabitSuggestionDraft").And.Contain("existingHabitId");
    }
}
