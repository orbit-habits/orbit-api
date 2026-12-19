using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Interfaces;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class ChatControllerTests
{
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, false)]
    [InlineData(false, "1", true)]
    [InlineData(true, "1", true)]
    [InlineData(false, "true", false)]
    [InlineData(true, "0", false)]
    [InlineData(false, "1,1", false)]
    public async Task EvalTraceHeader_IsMappedToRequestOptIn(bool stream, string? header, bool requested)
    {
        var action = typeof(ChatController).GetMethod(stream
            ? nameof(ChatController.ProcessChatStream) : nameof(ChatController.ProcessChat))!;
        var headerParameter = action.GetParameters().SingleOrDefault(parameter =>
            parameter.GetCustomAttribute<FromHeaderAttribute>()?.Name == "X-Orbit-Eval-Trace");
        headerParameter.Should().NotBeNull("evaluation tracing must be bound from the request header");
        headerParameter!.IsOptional.Should().BeTrue();
        headerParameter.DefaultValue.Should().BeNull();

        GivenTracedAccount("http-eval-request");

        var traceId = stream
            ? await StreamedTraceId(header)
            : ((ChatResponse)((OkObjectResult)await Real.ProcessChat("Find my habits", null, null,
                CancellationToken.None, evalTrace: header)).Value!).EvalTrace?.TraceId;

        traceId.Should().Be(requested ? "http-eval-request" : null);
    }

    private void GivenTracedAccount(string traceIdentifier)
    {
        Real.HttpContext.TraceIdentifier = traceIdentifier;
        Port<IFeatureFlagService>().GetEnabledKeysForUserAsync(UserId, Arg.Any<CancellationToken>())
            .Returns([FeatureFlagKeys.AiEvalTrace]);
        ModelReplies("Done");
    }

    private async Task<string?> StreamedTraceId(string? header)
    {
        await Real.ProcessChatStream("Find my habits", null, null, CancellationToken.None, evalTrace: header);
        return ChatTurnStreamTests.Events(Real).Last().GetProperty("response").TryGetProperty("evalTrace", out var trace)
            ? trace.GetProperty("traceId").GetString() : null;
    }

    [Fact]
    public async Task EvalTrace_StreamFinalCarriesTheResponseTrace()
    {
        GivenTracedAccount("request-trace");

        await Real.ProcessChatStream("Find my habits", null, null, CancellationToken.None, evalTrace: "1");

        Real.Response.Body.Position = 0;
        var body = await new StreamReader(Real.Response.Body).ReadToEndAsync();
        var finalLine = body.Split('\n').Single(line => line.StartsWith("data: ", StringComparison.Ordinal)
            && line.Contains("\"type\":\"final\"", StringComparison.Ordinal));
        using var final = JsonDocument.Parse(finalLine[6..]);
        final.RootElement.GetProperty("response").GetProperty("evalTrace").GetProperty("traceId")
            .GetString().Should().Be("request-trace");
        final.RootElement.GetProperty("evalTrace").GetRawText().Should()
            .Be(final.RootElement.GetProperty("response").GetProperty("evalTrace").GetRawText());
    }
}
