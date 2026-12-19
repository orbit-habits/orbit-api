#pragma warning disable OPENAI001

using System.ClientModel;
using System.ClientModel.Primitives;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Application.Common;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.AI;

namespace Orbit.Infrastructure.Tests.Services;

public class AiHabitSuggestionStreamTests
{
    private const string Answer = """{"emoji":"📖","frequencyUnit":"Day","frequencyQuantity":1,"days":["Monday"],"dueTime":"07:00"}""";

    private static readonly string[] AnswerDeltas =
        ["{\"emoji\":\"📖\",\"frequencyUnit\":\"Day\",", "\"frequencyQuantity\":1,\"days\":[\"Monday\"],", "\"dueTime\":\"07:00\"}"];

    private readonly IAiUsageRecorder _usage = Substitute.For<IAiUsageRecorder>();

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
    [InlineData("error")]
    [InlineData("failed")]
    [InlineData("cut")]
    [InlineData("truncated")]
    public async Task SuggestScheduleAsync_StreamFails_ReturnsAiUnavailable(string failure)
    {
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

        var result = await Service(handler, TimeSpan.FromMilliseconds(200)).SuggestScheduleAsync("Ler", "pt-BR");

        result.Error.Should().Be(ErrorMessages.AiUnavailable.Message);
    }

    [Fact]
    public async Task SuggestScheduleAsync_StreamedAnswer_TimesTheFirstTokenTheClosedObjectAndTheEnd()
    {
        var body = new PacedStream(Delta("{\"frequencyUnit\":"), Delta("\"Day\"}"),
            ResponsesTestData.Event(new StreamingResponseCompletedUpdate
            {
                Response = ResponsesTestData.Response("{\"frequencyUnit\":\"Day\"}")
            }));
        var timing = ModelStreamTiming.Begin();

        var result = await Service(new StreamHandler(body)).SuggestScheduleAsync("Ler", "pt-BR");

        result.IsSuccess.Should().BeTrue();
        timing.FirstTokenMs.Should().NotBeNull();
        timing.AnswerCompleteMs.Should().BeGreaterThan(timing.FirstTokenMs!.Value);
        timing.TotalMs.Should().BeGreaterThan(timing.AnswerCompleteMs!.Value);
    }

    private AiHabitSuggestionService Service(StreamHandler handler, TimeSpan? networkTimeout = null)
    {
        var responses = new ResponsesClient(new ApiKeyCredential("test-key"), new ResponsesClientOptions
        {
            Endpoint = new Uri("https://orbit.test/v1"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            NetworkTimeout = networkTimeout ?? TimeSpan.FromSeconds(30),
            RetryPolicy = new ClientRetryPolicy(0),
        });
        var client = new AiCompletionClient(responses, NullLogger<AiCompletionClient>.Instance, _usage);
        return new AiHabitSuggestionService(
            AiBudgetTestDouble.Wrap(client), NullLogger<AiHabitSuggestionService>.Instance);
    }

    /// <summary>Gives one event for each read, after a pause, so each event gets a later time than the one before.</summary>
    private sealed class PacedStream(params string[] events) : Stream
    {
        private readonly Queue<byte[]> _events = new(events.Select(Encoding.UTF8.GetBytes));
        private ReadOnlyMemory<byte> _pending;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pending.IsEmpty)
            {
                if (!_events.TryDequeue(out var next))
                    return 0;
                await Task.Delay(30, cancellationToken);
                _pending = next;
            }
            var count = Math.Min(buffer.Length, _pending.Length);
            _pending[..count].CopyTo(buffer);
            _pending = _pending[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
