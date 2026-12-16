#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Services;
using Orbit.Domain.Models;
using Microsoft.ML.Tokenizers;
using System.Text.Encodings.Web;

namespace Orbit.Infrastructure.Tests.AI;

public class AiOutputTokenLimitTests
{
    [Theory]
    [InlineData("proactive_item")]
    [InlineData("slip_alert")]
    [InlineData("daily_summary")]
    public async Task TruncatedAuxiliaryResponse_WarnsWithPurpose(string purpose)
    {
        var response = ResponsesTestData.Response("{}");
        response.Status = ResponseStatus.Incomplete;
        response.IncompleteStatusDetails = new() { Reason = ResponseIncompleteStatusReason.MaxOutputTokens };
        var logger = Substitute.For<ILogger<AiCompletionClient>>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        var handler = new LimitCapture(response);
        var client = new AiCompletionClient(new ResponsesClient(new System.ClientModel.ApiKeyCredential("test-key"),
            new ResponsesClientOptions
            {
                Endpoint = new Uri("https://orbit.test/v1"),
                Transport = new HttpClientPipelineTransport(new HttpClient(handler))
            }), logger, Substitute.For<IAiUsageRecorder>());

        await client.CompleteJsonAsync<object>("system", "continue", purpose: purpose);

        logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log")
            .Should().Contain(call => (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
                && ((IEnumerable<KeyValuePair<string, object?>>)call.GetArguments()[2]!)
                    .Any(property => property.Key == "Purpose" && (string?)property.Value == purpose));
    }

    [Theory]
    [InlineData("proactive_item", 512)]
    [InlineData("slip_alert", 512)]
    [InlineData("tag_suggestion", 1024)]
    [InlineData("habit_emoji_inference", 1024)]
    [InlineData("offer_selection", 1024)]
    [InlineData("habit_interpret_date", 128)]
    [InlineData("habit_drafts", 4096)]
    [InlineData("habit_suggest", 2048)]
    [InlineData("reschedule_suggestion", 2048)]
    [InlineData("retrospective", 2048)]
    [InlineData("goal_review", 2048)]
    [InlineData("daily_summary", 600)]
    [InlineData("text", 2048)]
    [InlineData("json", 2048)]
    public async Task Completions_EnforcePurposeCapForDirectAndBudgetedCalls(string purpose, int expected)
    {
        var handler = new LimitCapture();
        var client = new AiCompletionClient(new ResponsesClient(new System.ClientModel.ApiKeyCredential("test-key"),
            new ResponsesClientOptions
            {
                Endpoint = new Uri("https://orbit.test/v1"),
                Transport = new HttpClientPipelineTransport(new HttpClient(handler))
            }), NullLogger<AiCompletionClient>.Instance, Substitute.For<IAiUsageRecorder>());
        var budgeted = AiBudgetTestDouble.Wrap(client);
        await client.CompleteTextAsync("system", "hello", purpose: purpose);
        await client.CompleteJsonAsync<object>("system", "hello", maxOutputTokens: 8192, purpose: purpose);
        await budgeted.CompleteTextAsync("system", "hello", purpose: purpose);
        await budgeted.CompleteJsonAsync<object>("system", "hello", maxOutputTokens: 8192, purpose: purpose);

        handler.Limits.Should().Equal(expected, expected, expected, expected);
    }

    [Fact]
    public async Task OfferSelection_KeepsCapAndUsagePurposeAcrossContinuation()
    {
        var handler = new LimitCapture();
        var usage = Substitute.For<IAiUsageRecorder>();
        var client = new AiCompletionClient(new ResponsesClient(new System.ClientModel.ApiKeyCredential("test-key"),
            new ResponsesClientOptions
            {
                Endpoint = new Uri("https://orbit.test/v1"),
                Transport = new HttpClientPipelineTransport(new HttpClient(handler))
            }), NullLogger<AiCompletionClient>.Instance, usage);
        var service = new AiIntentService(AiBudgetTestDouble.Wrap(client), usage, NullLogger<AiIntentService>.Instance);
        var first = await service.SendWithToolsAsync(new("Select", "system", [], Guid.NewGuid()) { Purpose = "offer_selection" });
        first.IsSuccess.Should().BeTrue(first.Error);
        var second = await service.ContinueWithToolResultsAsync(first.Value.ConversationContext!, []);

        second.IsSuccess.Should().BeTrue(second.Error);
        handler.Limits.Should().Equal(1024, 1024);
        usage.ReceivedCalls().Should().HaveCount(2).And.OnlyContain(call => (string)call.GetArguments()[0]! == "offer_selection");
    }

    private sealed class LimitCapture(ResponseResult? response = null) : HttpMessageHandler
    {
        public List<int?> Limits { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Limits.Add(body.RootElement.TryGetProperty("max_output_tokens", out var limit) ? limit.GetInt32() : null);
            return new(HttpStatusCode.OK) { Content = new StringContent(ModelReaderWriter.Write(response ?? ResponsesTestData.Response("{}")).ToString(), Encoding.UTF8, "application/json") };
        }
    }
}
