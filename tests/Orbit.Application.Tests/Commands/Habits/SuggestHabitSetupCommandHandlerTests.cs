using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Habits;

public class SuggestHabitSetupCommandHandlerTests
{
    private readonly IPayGateService _payGate = Substitute.For<IPayGateService>();
    private readonly IHabitSuggestionService _suggestionService = Substitute.For<IHabitSuggestionService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IMemoryCache _cache = new MemoryCache(new MemoryCacheOptions());
    private readonly SuggestHabitSetupCommandHandler _handler;

    private static readonly Guid UserId = Guid.NewGuid();

    private static readonly DayOfWeek[] SuggestionDays = new[] { DayOfWeek.Monday };
    private static readonly string[] SubHabits = new[] { "Warm up" };

    public SuggestHabitSetupCommandHandlerTests()
    {
        _handler = new SuggestHabitSetupCommandHandler(
            _payGate, _suggestionService, _unitOfWork, _cache, NullLogger<SuggestHabitSetupCommandHandler>.Instance);
    }

    private static HabitSetupSuggestion SampleSuggestion() =>
        new("R", FrequencyUnit.Day, 1, SuggestionDays,
            IsFlexible: false, FlexibleTarget: null, DueTime: null,
            SubHabits: SubHabits, ChecklistItems: Array.Empty<string>());

    [Fact]
    public async Task Handle_ReservationFails_ReturnsFailureWithoutCallingProvider()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>())
            .Returns(Result.PayGateFailure("Monthly AI message limit reached"));

        var result = await _handler.Handle(
            new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(Result.PayGateErrorCode);
        await _suggestionService.DidNotReceive()
            .SuggestSetupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _payGate.Received(1)
            .TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Success_ReservesBeforeProviderAndReturnsSuggestion()
    {
        var calls = new List<string>();
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls.Add("reserve");
                return Result.Success();
            });
        _suggestionService.SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                calls.Add("provider");
                return Result.Success(SampleSuggestion());
            });

        var result = await _handler.Handle(
            new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Emoji.Should().Be("R");
        result.Value.IsComplete.Should().BeTrue();
        calls.Should().Equal("reserve", "provider");
        await _suggestionService.Received(1).SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SuggestionServiceFails_PropagatesFailureAfterReservation()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _suggestionService.SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<HabitSetupSuggestion>("AI service temporarily unavailable"));

        var result = await _handler.Handle(
            new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        await _payGate.Received(1)
            .TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SecondCallSameTitle_ServedFromCacheWithoutSecondProviderCallOrReservation()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _suggestionService.SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleSuggestion()));

        var command = new SuggestHabitSetupCommand(UserId, "Run", "en");
        await _handler.Handle(command, CancellationToken.None);
        var second = await _handler.Handle(command, CancellationToken.None);

        second.IsSuccess.Should().BeTrue();
        second.Value.Emoji.Should().Be("R");
        await _suggestionService.Received(1).SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>());
        await _payGate.Received(1)
            .TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
    }

    private static SuggestHabitSetupCommand ScheduleCommand() =>
        new(UserId, "Run", "en", HabitSetupStages.Schedule);

    private static HabitSetupSuggestion SampleSchedule() =>
        SampleSuggestion() with { SubHabits = [], IsComplete = false };

    private void AllowBothCalls()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _suggestionService.SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleSuggestion()));
        _suggestionService.SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleSchedule()));
    }

    [Fact]
    public async Task Handle_ScheduleStageTwice_ConsumesOneMessageAndMakesOnlyTheShortCall()
    {
        AllowBothCalls();

        var first = await _handler.Handle(ScheduleCommand(), CancellationToken.None);
        var second = await _handler.Handle(ScheduleCommand(), CancellationToken.None);

        first.Value.IsComplete.Should().BeFalse();
        second.Value.Should().Be(first.Value);
        await _payGate.Received(1).TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
        await _suggestionService.Received(1).SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>());
        await _suggestionService.DidNotReceive()
            .SuggestSetupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ScheduleStageAfterFullAnswer_ReturnsTheWholeSetupWithoutASecondMessage()
    {
        AllowBothCalls();

        await _handler.Handle(new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);
        var result = await _handler.Handle(ScheduleCommand(), CancellationToken.None);

        result.Value.IsComplete.Should().BeTrue();
        result.Value.SubHabits.Should().Equal(SubHabits);
        await _payGate.Received(1).TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
        await _suggestionService.DidNotReceive()
            .SuggestScheduleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_FullRouteAfterScheduleStage_DoesNotReadTheScheduleAnswer()
    {
        AllowBothCalls();

        await _handler.Handle(ScheduleCommand(), CancellationToken.None);
        var result = await _handler.Handle(new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        result.Value.IsComplete.Should().BeTrue();
        await _suggestionService.Received(1).SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ScheduleStageFails_PropagatesFailureAndKeepsNoPaidEntry()
    {
        AllowBothCalls();
        _suggestionService.SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<HabitSetupSuggestion>("AI service temporarily unavailable"));

        var first = await _handler.Handle(ScheduleCommand(), CancellationToken.None);
        var second = await _handler.Handle(ScheduleCommand(), CancellationToken.None);

        first.IsFailure.Should().BeTrue();
        second.IsFailure.Should().BeTrue();
        await _payGate.Received(2).TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ScheduleStageAtTheLimit_ReturnsThePayGateFailure()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>())
            .Returns(Result.PayGateFailure("Monthly AI message limit reached"));

        var result = await _handler.Handle(ScheduleCommand(), CancellationToken.None);

        result.ErrorCode.Should().Be(Result.PayGateErrorCode);
        await _suggestionService.DidNotReceive()
            .SuggestScheduleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_NewThenRepeatedTitle_LogsBothDurationsWithoutTheTitle()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _suggestionService.SuggestSetupAsync("Call Alice", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleSuggestion()));
        var logger = Substitute.For<ILogger<SuggestHabitSetupCommandHandler>>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var handler = new SuggestHabitSetupCommandHandler(_payGate, _suggestionService, _unitOfWork, _cache, logger);
        var command = new SuggestHabitSetupCommand(UserId, "Call Alice", "en");

        await handler.Handle(command, CancellationToken.None);
        await handler.Handle(command, CancellationToken.None);

        var logs = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log").ToArray();
        logs.Select(call => call.GetArguments()[0]).Should().Equal(LogLevel.Debug, LogLevel.Debug);
        var states = logs.Select(call => ((IEnumerable<KeyValuePair<string, object?>>)call.GetArguments()[2]!)
                .ToDictionary(item => item.Key, item => item.Value))
            .ToArray();
        states.Select(state => state["StageCode"]).Should().Equal("full", "full");
        states.Select(state => state["OutcomeCode"]).Should().Equal("ai", "cache");
        states.Should().OnlyContain(state => state.ContainsKey("SuggestionMs") && state.ContainsKey("LatencyMs"));
        states.SelectMany(state => state.Values).Should().NotContain("Call Alice");
    }
}
