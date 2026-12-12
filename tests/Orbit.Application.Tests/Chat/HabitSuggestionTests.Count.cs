using System.Text.Json;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Queries;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public partial class HabitSuggestionTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"count\":null}")]
    [InlineData("{\"count\":0}")]
    [InlineData("{\"count\":6}")]
    [InlineData("{\"count\":\"1\"}")]
    [InlineData("{\"count\":1.5}")]
    [InlineData("{\"count\":2147483648}")]
    public async Task SuggestTool_RejectsMissingOrInvalidCountBeforeDispatch(string json)
    {
        Generate(Draft());
        using var services = SuggestPipeline();

        var result = await new SuggestHabitsTool(services.GetRequiredService<IMediator>())
            .ExecuteAsync(JsonSerializer.Deserialize<JsonElement>(json), _userId, default);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("HABIT_SUGGESTION_INVALID");
        result.Error.Should().Be(ErrorCopy.Resolve("HABIT_SUGGESTION_INVALID", false));
        await _generator.DidNotReceive().GenerateAsync(Arg.Any<HabitSuggestionRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(HabitSuggestionsCard.MaxDrafts)]
    public async Task SuggestTool_DispatchesTheExplicitCount(int count)
    {
        Generate(Enumerable.Range(0, count).Select(index => Draft($"Habit {index}") with
        { DueTime = new(18 + index, 0), DueEndTime = new(18 + index, 15) }).ToArray());
        using var services = SuggestPipeline();

        var result = await new SuggestHabitsTool(services.GetRequiredService<IMediator>())
            .ExecuteAsync(JsonSerializer.SerializeToElement(new { instruction = "ideas", count }), _userId, default);

        result.Success.Should().BeTrue(result.Error);
        result.Payload.Should().BeOfType<HabitSuggestionsCard>().Which.Drafts.Should().HaveCount(count);
        await _generator.Received(1).GenerateAsync(Arg.Is<HabitSuggestionRequest>(request => request.Count == count), Arg.Any<CancellationToken>());
    }

    private ServiceProvider SuggestPipeline()
    {
        var services = new ServiceCollection().AddRealPipeline();
        services.AddSingleton(Service()).AddSingleton(Substitute.For<IUnitOfWork>());
        return services.BuildServiceProvider();
    }
}
