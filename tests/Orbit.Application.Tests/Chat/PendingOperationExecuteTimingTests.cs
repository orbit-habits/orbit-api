using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

public class PendingOperationExecuteTimingTests
{
    [Theory]
    [InlineData("approved", null, null, true)]
    [InlineData("changed", null, null, false)]
    [InlineData("approved", "title_required", "validation_error", false)]
    [InlineData("approved", "parent_choice_required", "parent_choice_required", false)]
    public async Task CheckExecution_AccountChanges_BuildsOnePreview(
        string currentFingerprint, string? itemError, string? expectedError, bool expectedCurrent)
    {
        var previewer = Substitute.For<IPendingOperationChangePreviewer>();
        var item = new PendingOperationItem("0/a", Guid.NewGuid(), "Water", [], "state",
            ValidationErrors: itemError is null ? null : [new PendingOperationValidationError("title", itemError, itemError)]);
        previewer.PreviewAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>(),
                Arg.Any<AgentClientContext?>())
            .Returns(Result.Success<PendingOperationChangePreview?>(new([], 1, [item], currentFingerprint)));
        var service = new PendingOperationRevisionService(Substitute.For<IPendingAgentOperationStore>(), previewer,
            Substitute.For<IValidator<RevisePendingOperationRequest>>(), new AiToolRegistry([]));
        var execution = new PendingAgentOperationExecution(Guid.NewGuid(), AccountChangeSet.CapabilityId,
            AccountChangeSet.OperationName, JsonSerializer.SerializeToElement(new { }), AgentExecutionSurface.Chat,
            AgentConfirmationRequirement.FreshConfirmation, PreviewFingerprint: "approved");

        var result = await service.CheckExecutionAsync(Guid.NewGuid(), execution, default);

        result.Should().Be((expectedError, expectedCurrent));
        previewer.ReceivedCalls().Should().ContainSingle();
    }

    [Fact]
    public void Timing_CallerCancelsDuringApply_LogsPhasesAndEveryCommand()
    {
        var clock = new ChatTimingClock();
        var logger = new RecordingLogger();
        var interceptor = new SlowQueryCommandInterceptor(
            NullLogger<SlowQueryCommandInterceptor>.Instance, new DatabaseConnectionSettings());
        using var caller = new CancellationTokenSource();

        using (var timing = new PendingOperationExecuteTiming(logger, Guid.NewGuid(), "trace", caller.Token, clock))
        {
            timing.OperationId = AccountChangeSet.OperationName;
            interceptor.LogIfSlow(TimeSpan.FromMilliseconds(20));
            clock.Advance(100);
            timing.Enter(PendingExecutePhase.Apply);
            interceptor.LogIfSlow(TimeSpan.FromMilliseconds(900));
            clock.Advance(15_000);
            caller.Cancel();
        }

        logger.Messages.Should().ContainSingle().Which.Should()
            .Contain("apply_account_changes execute took 15100ms: check 100ms, apply 15000ms, detail 0ms")
            .And.Contain("2 database commands took 920ms")
            .And.Contain("last phase Apply; caller canceled True");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
