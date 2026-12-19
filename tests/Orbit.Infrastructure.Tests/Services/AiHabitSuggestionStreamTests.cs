#pragma warning disable OPENAI001

using System.ClientModel.Primitives;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Application.Common;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.AI;

namespace Orbit.Infrastructure.Tests.Services;

public class AiHabitSuggestionStreamTests
{
    private const string Answer = """{"emoji":"📖","frequencyUnit":"Day","frequencyQuantity":1,"days":["Monday"],"dueTime":"07:00"}""";

    private static readonly string[] AnswerDeltas =
        ["{\"emoji\":\"📖\",\"frequencyUnit\":\"Day\",", "\"frequencyQuantity\":1,\"days\":[\"Monday\"],", "\"dueTime\":\"07:00\"}"];

    private readonly IAiUsageRecorder _usage = Substitute.For<IAiUsageRecorder>();
    private readonly ILogger<AiHabitSuggestionService> _log = Substitute.For<ILogger<AiHabitSuggestionService>>();

    private static string Delta(string text) => ResponsesTestData.Event(new StreamingResponseOutputTextDeltaUpdate
    {
        Delta = text,
        ItemId = "msg_test",
        OutputIndex = 0,
        ContentIndex = 0
    });

    [Fact]
    public async Task SuggestScheduleAsync_StreamedAnswer_GivesTheSameScheduleAsTheFullAnswer()
    {
        var handler = new StreamHandler(ResponsesTestData.Stream(ResponsesTestData.Response(Answer, 11, 13), AnswerDeltas));

        var streamed = await Service(handler).SuggestScheduleAsync("Ler", "pt-BR");
        var full = await Service(new StreamHandler(ResponsesTestData.Text(Answer))).SuggestSetupAsync("Ler", "pt-BR");

        streamed.Value.Should().BeEquivalentTo(full.Value, options => options.Excluding(value => value.IsComplete));
        handler.RequestBody.Should().Contain("\"stream\":true");
        await _usage.Received(1).RecordAsync("habit_suggest", "gpt-6-luna", 0, 11, 13, 24,
            Arg.Any<CancellationToken>(), Arg.Any<Guid?>(), Arg.Any<Orbit.Domain.Models.AiCallTelemetry?>(), 0, 0);
    }

    [Fact]
    public async Task SuggestSetupAsync_And_SuggestDetailsAsync_DoNotStream()
    {
        var handler = new StreamHandler(ResponsesTestData.Text(Answer));

        await Service(handler).SuggestSetupAsync("Ler", "pt-BR");
        handler.RequestBody.Should().NotContain("\"stream\":true");
        await Service(handler).SuggestDetailsAsync("Ler", "pt-BR");
        handler.RequestBody.Should().NotContain("\"stream\":true");
    }

    [Theory]
    [InlineData("error", "AI response stream reported an error.")]
    [InlineData("failed", "AI response did not complete successfully.")]
    [InlineData("cut", "AI response stream ended before a terminal event.")]
    [InlineData("truncated", "*open JSON object*")]
    public async Task SuggestScheduleAsync_StreamFails_ReturnsAiUnavailable(string failure, string logged)
    {
        var timing = ModelStreamTiming.Begin();
        var response = ResponsesTestData.Response();
        response.Status = failure == "failed" ? ResponseStatus.Failed : ResponseStatus.Incomplete;
        var body = Delta("{\"emoji\":") + failure switch
        {
            "error" => "data: {\"type\":\"error\",\"sequence_number\":2,\"code\":\"server_error\",\"message\":\"bad\"}\n\n",
            "failed" => ResponsesTestData.Event(new StreamingResponseFailedUpdate { Response = response }),
            "truncated" => ResponsesTestData.Event(new StreamingResponseIncompleteUpdate
            {
                Response = ResponsesTestData.Response("{\"emoji\":")
            }),
            _ => string.Empty
        };

        var result = await Service(new StreamHandler(body)).SuggestScheduleAsync("Ler", "pt-BR");

        result.Error.Should().Be(ErrorMessages.AiUnavailable.Message);
        LoggedFailure().Message.Should().Match(logged);
        timing.AnswerCompleteMs.Should().BeNull();
    }

    [Fact]
    public async Task SuggestScheduleAsync_QuotaExhausted_ReturnsTheQuotaError()
    {
        var handler = new StreamHandler("""{"error":{"code":"insufficient_quota"}}""", HttpStatusCode.TooManyRequests);

        var result = await Service(handler).SuggestScheduleAsync("Ler", "pt-BR");

        result.Error.Should().Be(ErrorMessages.AiProviderQuotaExhausted.Message);
    }

    [Fact]
    public async Task SuggestScheduleAsync_StreamStallsPastTheNetworkTimeout_ReturnsAiUnavailable()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Delta("{")));
        var handler = new StreamHandler(pipe.Reader.AsStream());

        var result = await Service(handler).SuggestScheduleAsync("Ler", "pt-BR");

        result.Error.Should().Be(ErrorMessages.AiUnavailable.Message);
        LoggedFailure().Message.Should().Be("AI response stream timed out.");
    }

    [Fact]
    public async Task SuggestScheduleAsync_StreamedAnswer_TimesTheFirstTokenTheClosedObjectAndTheEnd()
    {
        var clock = new FakeTimeProvider();
        var body = new PacedStream(clock, Delta("{\"emoji\":\"}\","), Delta("\"frequencyUnit\":\"Day\"}"), Delta(" "),
            ResponsesTestData.Event(new StreamingResponseCompletedUpdate
            {
                Response = ResponsesTestData.Response("{\"frequencyUnit\":\"Day\"}")
            }));
        var timing = ModelStreamTiming.Begin();

        var result = await Service(new StreamHandler(body), clock).SuggestScheduleAsync("Ler", "pt-BR");

        result.IsSuccess.Should().BeTrue();
        (timing.FirstTokenMs, timing.AnswerCompleteMs, timing.TotalMs).Should().Be((100L, 200L, 400L));
    }

    [Fact]
    public async Task SuggestScheduleAsync_AnswerIsNotAnObject_LeavesTheScheduleTimeUnset()
    {
        var timing = ModelStreamTiming.Begin();
        var body = ResponsesTestData.Stream(ResponsesTestData.Response("[1]"), "[1", "]");

        await Service(new StreamHandler(body)).SuggestScheduleAsync("Ler", "pt-BR");

        timing.FirstTokenMs.Should().NotBeNull();
        timing.TotalMs.Should().NotBeNull();
        timing.AnswerCompleteMs.Should().BeNull();
    }

    private Exception LoggedFailure() => _log.ReceivedCalls()
        .Where(call => call.GetMethodInfo().Name == "Log")
        .Select(call => call.GetArguments()[3]).OfType<Exception>().Single();

    /// <summary>The buffered client waits 90 s for bytes and the streaming client 1 s, so a stall tells them apart.</summary>
    private AiHabitSuggestionService Service(StreamHandler handler, TimeProvider? clock = null)
    {
        _log.IsEnabled(default).ReturnsForAnyArgs(true);
        var settings = Options.Create(new AiSettings { ApiKey = "test-key", NetworkTimeoutSeconds = 1, MaxRetries = 7 });
        var client = new AiCompletionClient(settings, NullLogger<AiCompletionClient>.Instance, _usage,
            new HttpClientPipelineTransport(new HttpClient(handler)), clock);
        return new AiHabitSuggestionService(AiBudgetTestDouble.Wrap(client), _log);
    }

    /// <summary>Moves the clock 100 ms before it gives each event, so each event has its own time.</summary>
    private sealed class PacedStream(FakeTimeProvider clock, params string[] events) : MemoryStream
    {
        private readonly Queue<byte[]> _events = new(events.Select(Encoding.UTF8.GetBytes));

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position == Length && _events.TryDequeue(out var next))
            {
                clock.Advance(TimeSpan.FromMilliseconds(100));
                Write(next);
                Position -= next.Length;
            }
            return base.Read(buffer, offset, count);
        }
    }

    private sealed class StreamHandler(Stream body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public StreamHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
            : this(new MemoryStream(Encoding.UTF8.GetBytes(body)), status)
        {
        }

        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (body.CanSeek)
                body.Position = 0;
            return new HttpResponseMessage(status) { RequestMessage = request, Content = new StreamContent(body) };
        }
    }
}
