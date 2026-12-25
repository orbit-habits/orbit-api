using System.Linq.Expressions;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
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

    private const int FreeLimit = 5;
    private static readonly DateOnly Today = new(2026, 12, 17);
    private readonly User _freeUser = User.Create("Alex", "alex@test.com").Value;

    private int MessagesUsed => _freeUser.GetAiMessagesUsedForQuota(Today);

    private SuggestHabitSetupCommandHandler HandlerWithRealPayGate(
        ILogger<SuggestHabitSetupCommandHandler>? logger = null)
    {
        _freeUser.StartTrial(DateTime.UtcNow.AddDays(-1));
        var users = Substitute.For<IGenericRepository<User>>();
        users.FindOneTrackedAsync(
                Arg.Any<Expression<Func<User, bool>>>(),
                Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(_freeUser);
        var appConfig = Substitute.For<IAppConfigService>();
        appConfig.GetAsync(AppConfigKeys.FreeAiMessagesPerDay, AppConstants.DefaultFreeAiMessages, Arg.Any<CancellationToken>())
            .Returns(FreeLimit);
        var userDates = Substitute.For<IUserDateService>();
        userDates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        var payGate = new PayGateService(Substitute.For<IGenericRepository<Habit>>(), users, appConfig, userDates,
            Substitute.For<IFeatureFlagService>());

        return new SuggestHabitSetupCommandHandler(payGate, _suggestionService, _unitOfWork, _cache,
            logger ?? NullLogger<SuggestHabitSetupCommandHandler>.Instance);
    }

    private void AnswerBothModelCalls()
    {
        _suggestionService.SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleSuggestion()));
        _suggestionService.SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleSchedule()));
    }

    [Fact]
    public async Task Handle_ScheduleStageTwice_ConsumesOneMessageAndMakesOnlyTheShortCall()
    {
        AnswerBothModelCalls();
        var logger = Substitute.For<ILogger<SuggestHabitSetupCommandHandler>>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var handler = HandlerWithRealPayGate(logger);
        MessagesUsed.Should().Be(0);

        var first = await handler.Handle(ScheduleCommand(), CancellationToken.None);
        MessagesUsed.Should().Be(1);
        var second = await handler.Handle(ScheduleCommand(), CancellationToken.None);

        MessagesUsed.Should().Be(1);
        first.Value.IsComplete.Should().BeFalse();
        second.Value.Should().Be(first.Value);
        var states = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log")
            .Select(call => ((IEnumerable<KeyValuePair<string, object?>>)call.GetArguments()[2]!)
                .ToDictionary(item => item.Key, item => item.Value))
            .ToArray();
        states.Select(state => state["StageCode"]).Should().Equal("schedule", "schedule");
        states.Select(state => state["OutcomeCode"]).Should().Equal("ai", "cache");
        await _suggestionService.Received(1).SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>());
        await _suggestionService.DidNotReceive()
            .SuggestSetupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ScheduleStage_LogsTheModelTimesOfTheAiCallOnly()
    {
        AnswerBothModelCalls();
        _suggestionService.SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Yield();
                ModelStreamTiming.Current!.FirstTokenMs = 11;
                ModelStreamTiming.Current.AnswerCompleteMs = 22;
                ModelStreamTiming.Current.TotalMs = 33;
                return Result.Success(SampleSchedule());
            });
        var logger = Substitute.For<ILogger<SuggestHabitSetupCommandHandler>>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var handler = HandlerWithRealPayGate(logger);

        await handler.Handle(ScheduleCommand(), CancellationToken.None);
        await handler.Handle(ScheduleCommand(), CancellationToken.None);

        var states = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log")
            .Select(call => ((IEnumerable<KeyValuePair<string, object?>>)call.GetArguments()[2]!)
                .ToDictionary(item => item.Key, item => item.Value))
            .ToArray();
        states.Select(state => state["FirstTokenMs"]).Should().Equal(11L, null);
        states.Select(state => state["ScheduleMs"]).Should().Equal(22L, null);
        states.Select(state => state["ModelMs"]).Should().Equal(33L, null);
    }

    [Fact]
    public async Task Handle_ScheduleStageAfterFullAnswer_ReturnsTheWholeSetupWithoutASecondMessage()
    {
        AnswerBothModelCalls();
        var handler = HandlerWithRealPayGate();

        await handler.Handle(new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);
        MessagesUsed.Should().Be(1);
        var result = await handler.Handle(ScheduleCommand(), CancellationToken.None);

        MessagesUsed.Should().Be(1);
        result.Value.IsComplete.Should().BeTrue();
        result.Value.SubHabits.Should().Equal(SubHabits);
        await _suggestionService.DidNotReceive()
            .SuggestScheduleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_FullRouteAfterScheduleStage_DoesNotReadTheScheduleAnswer()
    {
        AnswerBothModelCalls();
        var handler = HandlerWithRealPayGate();

        await handler.Handle(ScheduleCommand(), CancellationToken.None);
        MessagesUsed.Should().Be(1);
        var result = await handler.Handle(new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        MessagesUsed.Should().Be(2);
        result.Value.IsComplete.Should().BeTrue();
        await _suggestionService.Received(1).SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ScheduleStageFails_PropagatesFailureAndKeepsNoPaidEntry()
    {
        AnswerBothModelCalls();
        _suggestionService.SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<HabitSetupSuggestion>("AI service temporarily unavailable"));
        var handler = HandlerWithRealPayGate();

        var first = await handler.Handle(ScheduleCommand(), CancellationToken.None);
        MessagesUsed.Should().Be(0);
        var second = await handler.Handle(ScheduleCommand(), CancellationToken.None);

        MessagesUsed.Should().Be(0);
        first.IsFailure.Should().BeTrue();
        second.IsFailure.Should().BeTrue();
        AnswerBothModelCalls();
        (await handler.Handle(ScheduleCommand(), CancellationToken.None)).IsSuccess.Should().BeTrue();
        MessagesUsed.Should().Be(1);
    }

    [Fact]
    public async Task Handle_ScheduleStageAtTheLimit_ReturnsThePayGateFailure()
    {
        var handler = HandlerWithRealPayGate();
        for (var used = 0; used < FreeLimit; used++)
            _freeUser.IncrementAiMessageCount(Today);

        var result = await handler.Handle(ScheduleCommand(), CancellationToken.None);

        result.ErrorCode.Should().Be(Result.PayGateErrorCode);
        MessagesUsed.Should().Be(FreeLimit);
        await _suggestionService.DidNotReceive()
            .SuggestScheduleAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static SuggestHabitSetupCommand DetailsCommand() =>
        new(UserId, "Run", "en", HabitSetupStages.Details);

    private static HabitSetupSuggestion SampleDetails() =>
        new(null, null, null, [], IsFlexible: false, FlexibleTarget: null, DueTime: null,
            SubHabits: ["Stretch", "Run"], ChecklistItems: [], IsComplete: false);

    private void AnswerEveryModelCall()
    {
        AnswerBothModelCalls();
        _suggestionService.SuggestDetailsAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Success(SampleDetails()));
    }

    [Fact]
    public async Task Handle_ScheduleThenDetails_ConsumesOneMessageAndMakesTheDetailsCallOnce()
    {
        AnswerEveryModelCall();
        var logger = Substitute.For<ILogger<SuggestHabitSetupCommandHandler>>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var handler = HandlerWithRealPayGate(logger);

        await handler.Handle(ScheduleCommand(), CancellationToken.None);
        var result = await handler.Handle(DetailsCommand(), CancellationToken.None);

        MessagesUsed.Should().Be(1);
        result.IsSuccess.Should().BeTrue();
        await _suggestionService.Received(1).SuggestDetailsAsync("Run", "en", Arg.Any<CancellationToken>());
        await _suggestionService.Received(1).SuggestScheduleAsync("Run", "en", Arg.Any<CancellationToken>());
        await _suggestionService.DidNotReceive()
            .SuggestSetupAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        var states = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log")
            .Select(call => ((IEnumerable<KeyValuePair<string, object?>>)call.GetArguments()[2]!)
                .ToDictionary(item => item.Key, item => item.Value))
            .ToArray();
        states.Select(state => state["StageCode"]).Should().Equal("schedule", "details");
        states.Select(state => state["OutcomeCode"]).Should().Equal("ai", "ai");
    }

    [Fact]
    public async Task Handle_ScheduleThenDetails_ReturnsTheWholeSetupInTheOldShape()
    {
        AnswerEveryModelCall();
        var handler = HandlerWithRealPayGate();

        await handler.Handle(ScheduleCommand(), CancellationToken.None);
        var result = await handler.Handle(DetailsCommand(), CancellationToken.None);

        result.Value.Should().BeEquivalentTo(new HabitSetupSuggestion(
            "R", FrequencyUnit.Day, 1, SuggestionDays, IsFlexible: false, FlexibleTarget: null, DueTime: null,
            SubHabits: ["Stretch", "Run"], ChecklistItems: [], IsComplete: true));
    }

    [Fact]
    public async Task Handle_DetailsWithoutScheduleAnswer_ConsumesOneMessageAndMakesTheFullCall()
    {
        AnswerEveryModelCall();
        var handler = HandlerWithRealPayGate();

        var result = await handler.Handle(DetailsCommand(), CancellationToken.None);

        MessagesUsed.Should().Be(1);
        result.Value.IsComplete.Should().BeTrue();
        await _suggestionService.Received(1).SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>());
        await _suggestionService.DidNotReceive()
            .SuggestDetailsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_DetailsRepeated_IsAFullCacheHitAndTheScheduleEntryIsGone()
    {
        AnswerEveryModelCall();
        var handler = HandlerWithRealPayGate();

        await handler.Handle(ScheduleCommand(), CancellationToken.None);
        var first = await handler.Handle(DetailsCommand(), CancellationToken.None);
        var second = await handler.Handle(DetailsCommand(), CancellationToken.None);
        var full = await handler.Handle(new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        MessagesUsed.Should().Be(1);
        second.Value.Should().Be(first.Value);
        full.Value.Should().Be(first.Value);
        await _suggestionService.Received(1).SuggestDetailsAsync("Run", "en", Arg.Any<CancellationToken>());
        HabitSetupSuggestionCache.TryGetSchedule(_cache, UserId, "Run", "en", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_DetailsFailsAfterPaidSchedule_KeepsTheScheduleEntryAndTheRetryIsFree()
    {
        AnswerEveryModelCall();
        _suggestionService.SuggestDetailsAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(
                Result.Failure<HabitSetupSuggestion>("AI service temporarily unavailable"),
                Result.Success(SampleDetails()));
        var logger = Substitute.For<ILogger<SuggestHabitSetupCommandHandler>>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var handler = HandlerWithRealPayGate(logger);

        await handler.Handle(ScheduleCommand(), CancellationToken.None);
        var failed = await handler.Handle(DetailsCommand(), CancellationToken.None);
        var retry = await handler.Handle(DetailsCommand(), CancellationToken.None);

        failed.IsFailure.Should().BeTrue();
        retry.IsSuccess.Should().BeTrue();
        retry.Value.IsComplete.Should().BeTrue();
        MessagesUsed.Should().Be(1);
        await _suggestionService.Received(2).SuggestDetailsAsync("Run", "en", Arg.Any<CancellationToken>());
        var outcomes = logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log")
            .Select(call => ((IEnumerable<KeyValuePair<string, object?>>)call.GetArguments()[2]!)
                .ToDictionary(item => item.Key, item => item.Value)["OutcomeCode"])
            .ToArray();
        outcomes.Should().Equal("ai", "failed", "ai");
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
        states.Select(state => state["OutcomeCode"]).Should().Equal("ai", "cache");
        states.Should().OnlyContain(state => state.ContainsKey("SuggestionMs") && state.ContainsKey("LatencyMs"));
        states.SelectMany(state => state.Values).Should().NotContain("Call Alice");
    }

    [Fact]
    public async Task Handle_AiFails_GivesTheMessageBack()
    {
        _payGate.TryConsumeAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _suggestionService.SuggestSetupAsync("Run", "en", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<HabitSetupSuggestion>("AI service temporarily unavailable"));

        await _handler.Handle(new SuggestHabitSetupCommand(UserId, "Run", "en"), CancellationToken.None);

        await _payGate.Received(1).RefundLastAiMessage(UserId, _unitOfWork, Arg.Any<CancellationToken>());
    }
}
