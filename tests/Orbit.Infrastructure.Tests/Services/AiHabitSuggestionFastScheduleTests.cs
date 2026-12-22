#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.AI;
using Dto = Orbit.Infrastructure.Services.AiHabitSuggestionService.HabitSuggestionDto;

namespace Orbit.Infrastructure.Tests.Services;

public class AiHabitSuggestionFastScheduleTests
{
    private static readonly Guid UserId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly JsonSerializerOptions DeserializeOptions = new() { PropertyNameCaseInsensitive = true };

    [Fact]
    public async Task SuggestScheduleAsync_OnReasoningModel_DispatchesZeroTemperatureAndNoneReasoningWithoutEncryptedReasoning()
    {
        var handler = new CaptureHandler(ResponsesTestData.Stream(ResponsesTestData.Response(
            """{"emoji":"📖","frequencyUnit":"Day","frequencyQuantity":1}""")));
        var reserved = 0L;
        var budget = Substitute.For<IAiDailyBudget>();
        budget.ReserveAsync(UserId, Arg.Do<long>(value => reserved = value), Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        using var context = AiCallContext.Begin(UserId);

        var result = await BuildService(handler, budget: budget).SuggestScheduleAsync("Ler", "pt-BR");

        result.IsSuccess.Should().BeTrue();
        using var document = JsonDocument.Parse(handler.LastRequestBody!);
        var root = document.RootElement;
        root.GetProperty("model").GetString().Should().Be("gpt-6-luna");
        root.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("none");
        root.GetProperty("temperature").GetDouble().Should().Be(0.0);
        root.TryGetProperty("include", out _).Should().BeFalse();
        root.GetProperty("stream").GetBoolean().Should().BeTrue();
        root.GetProperty("max_output_tokens").GetInt32().Should().Be(512);
        reserved.Should().Be(541L);
    }

    [Fact]
    public async Task SuggestSetupAsync_And_SuggestDetailsAsync_KeepLowReasoningAndEncryptedContent()
    {
        var handler = new CaptureHandler(ResponsesTestData.Text(
            """{"emoji":"📖","frequencyUnit":"Day","frequencyQuantity":1,"checklistItems":["Chapter 1"]}"""));
        using var context = AiCallContext.Begin(UserId);
        var service = BuildService(handler);

        await service.SuggestSetupAsync("Ler", "pt-BR");
        using var fullDoc = JsonDocument.Parse(handler.LastRequestBody!);
        fullDoc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("low");
        fullDoc.RootElement.TryGetProperty("temperature", out _).Should().BeFalse();
        fullDoc.RootElement.GetProperty("include")[0].GetString().Should().Be("reasoning.encrypted_content");

        await service.SuggestDetailsAsync("Ler", "pt-BR");
        using var detailsDoc = JsonDocument.Parse(handler.LastRequestBody!);
        detailsDoc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString().Should().Be("low");
        detailsDoc.RootElement.TryGetProperty("temperature", out _).Should().BeFalse();
        detailsDoc.RootElement.GetProperty("include")[0].GetString().Should().Be("reasoning.encrypted_content");
    }

    [Fact]
    public async Task SuggestScheduleAsync_OnNonReasoningModel_SendsZeroTemperatureWithoutReasoningBlock()
    {
        var handler = new CaptureHandler(ResponsesTestData.Stream(ResponsesTestData.Response(
            """{"emoji":"📖","frequencyUnit":"Day","frequencyQuantity":1}""")));
        using var context = AiCallContext.Begin(UserId);

        var result = await BuildService(handler, subTaskModel: "gpt-4.1-mini").SuggestScheduleAsync("Ler", "pt-BR");

        result.IsSuccess.Should().BeTrue();
        using var document = JsonDocument.Parse(handler.LastRequestBody!);
        var root = document.RootElement;
        root.GetProperty("model").GetString().Should().Be("gpt-4.1-mini");
        root.GetProperty("temperature").GetDouble().Should().Be(0.0);
        root.TryGetProperty("reasoning", out _).Should().BeFalse();
        root.TryGetProperty("include", out _).Should().BeFalse();
    }

    [Fact]
    public void MapSuggestion_FlexibleOncePerDay_NormalizesToPlainDailySchedule()
    {
        var dto = JsonSerializer.Deserialize<Dto>(
            """{"emoji":"📚","frequencyUnit":"Day","frequencyQuantity":1,"isFlexible":true,"flexibleTarget":1}""",
            DeserializeOptions);

        var result = AiHabitSuggestionService.MapSuggestion(dto);

        result.Value.Should().BeEquivalentTo(new HabitSetupSuggestion(
            "📚", FrequencyUnit.Day, 1, [], false, null, null, [], []));
    }

    [Theory]
    [InlineData("Day", 2)]
    [InlineData("Week", 1)]
    public void MapSuggestion_FlexibleMultiDayOrMultiCount_KeepsFlexibleTarget(string unit, int target)
    {
        var dto = JsonSerializer.Deserialize<Dto>(
            $$"""{"emoji":"🏊","frequencyUnit":"{{unit}}","frequencyQuantity":1,"isFlexible":true,"flexibleTarget":{{target}}}""",
            DeserializeOptions);

        var result = AiHabitSuggestionService.MapSuggestion(dto);

        result.Value.IsFlexible.Should().BeTrue();
        result.Value.FlexibleTarget.Should().Be(target);
        result.Value.FrequencyQuantity.Should().Be(1);
    }

    [Fact]
    public void BuildSchedulePrompt_ClarifiesRecurringTaxesWeeklyUpkeepAndHalfYearlyCadence()
    {
        var prompt = AiHabitSuggestionService.BuildSchedulePrompt("Pagar o IPVA", "pt-BR");

        prompt.Should().ContainAll(
            "pay annual tax",
            "weekly recreation and household upkeep",
            "\"frequencyUnit\" \"Month\", \"frequencyQuantity\" 6");
        prompt.Should().NotContain("file taxes");
    }

    private static AiHabitSuggestionService BuildService(
        CaptureHandler handler,
        string subTaskModel = "gpt-6-luna",
        IAiDailyBudget? budget = null)
    {
        var settings = Options.Create(new AiSettings
        {
            ApiKey = "test-key",
            BaseUrl = "https://orbit.test/v1",
            Model = "gpt-6-luna",
            SubTaskModel = subTaskModel,
            Pricing = new Dictionary<string, AiModelPrice>
            {
                ["gpt-6-luna"] = new() { InputPerMillionUsd = 0.1m, CachedInputPerMillionUsd = 0.01m, CacheWritePerMillionUsd = 0.125m, OutputPerMillionUsd = 0.5m },
                ["gpt-4.1-mini"] = new() { InputPerMillionUsd = 0.4m, CachedInputPerMillionUsd = 0.1m, OutputPerMillionUsd = 1.6m }
            }
        });
        var inner = new AiCompletionClient(
            settings,
            NullLogger<AiCompletionClient>.Instance,
            Substitute.For<IAiUsageRecorder>(),
            new HttpClientPipelineTransport(new HttpClient(handler)));
        var resolvedBudget = budget ?? Substitute.For<IAiDailyBudget>();
        if (budget is null)
            resolvedBudget.ReserveAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var estimator = new AiRequestCostEstimator(new MemoryCache(new MemoryCacheOptions()), settings);
        var budgeted = new BudgetedAiCompletionClient(
            inner,
            resolvedBudget,
            Substitute.For<IHttpContextAccessor>(),
            NullLogger<BudgetedAiCompletionClient>.Instance,
            estimator);
        return new AiHabitSuggestionService(budgeted, NullLogger<AiHabitSuggestionService>.Instance);
    }

    private sealed class CaptureHandler(string body) : HttpMessageHandler
    {
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
