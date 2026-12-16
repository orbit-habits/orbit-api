using FluentAssertions;
using NSubstitute;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Calendar.Validators;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using System.Linq.Expressions;

namespace Orbit.Application.Tests.Commands.Calendar;

public class DismissCalendarSuggestionsCommandHandlerTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private readonly IGenericRepository<GoogleCalendarSyncSuggestion> _repository = Substitute.For<IGenericRepository<GoogleCalendarSyncSuggestion>>();
    private readonly IGenericRepository<User> _users = Substitute.For<IGenericRepository<User>>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly DismissCalendarSuggestionsCommandHandler _handler;

    public DismissCalendarSuggestionsCommandHandlerTests()
    {
        GivenCaller(pro: true);
        var payGate = new PayGateService(Substitute.For<IGenericRepository<Habit>>(), _users, Substitute.For<IAppConfigService>(),
            Substitute.For<IUserDateService>(), Substitute.For<IFeatureFlagService>());
        _handler = new(_repository, payGate, _unitOfWork);
    }

    private void GivenCaller(bool pro)
    {
        var user = User.Create("Caller", "caller@example.com").Value;
        user.StartTrial(DateTime.UtcNow.AddDays(pro ? 7 : -1));
        _users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(user);
    }

    private static GoogleCalendarSyncSuggestion Suggestion(int index) =>
        GoogleCalendarSyncSuggestion.Create(UserId, $"event-{index}", $"Event {index}", DateTime.UtcNow, "{}", DateTime.UtcNow);

    private void Owns(params GoogleCalendarSyncSuggestion[] suggestions) =>
        _repository.FindTrackedAsync(Arg.Any<Expression<Func<GoogleCalendarSyncSuggestion, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(suggestions);

    [Fact]
    public async Task Handle_EightyItems_LoadsOnceAndSavesOnce()
    {
        var suggestions = Enumerable.Range(0, 80).Select(Suggestion).ToArray();
        Owns(suggestions);

        var result = await _handler.Handle(new(UserId, suggestions.Select(s => s.Id).ToList()), default);

        result.Value.Results.Should().HaveCount(80).And.OnlyContain(item => item.Status == "success");
        suggestions.Should().OnlyContain(s => s.DismissedAtUtc != null);
        await _repository.Received(1).FindTrackedAsync(Arg.Any<Expression<Func<GoogleCalendarSyncSuggestion, bool>>>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_UnknownOrForeignId_IsReportedAndTheRestAreDismissed()
    {
        var mine = Suggestion(1);
        var missing = Guid.NewGuid();
        Owns(mine);

        var result = await _handler.Handle(new(UserId, [mine.Id, missing]), default);

        result.Value.Results.Select(item => (item.Index, item.Status)).Should().Equal((0, "success"), (1, "not_found"));
        result.Value.Results[1].SuggestionId.Should().Be(missing);
        mine.DismissedAtUtc.Should().NotBeNull();
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_NothingOwned_SavesNothing()
    {
        Owns();

        var result = await _handler.Handle(new(UserId, [Guid.NewGuid()]), default);

        result.Value.Results.Should().ContainSingle().Which.Status.Should().Be("not_found");
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync();
    }

    [Fact]
    public async Task Handle_FreeCaller_IsRefusedByThePayGateAndReadsAndWritesNothing()
    {
        GivenCaller(pro: false);

        var result = await _handler.Handle(new(UserId, [Guid.NewGuid()]), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(Result.PayGateErrorCode);
        await _repository.DidNotReceiveWithAnyArgs().FindTrackedAsync(default!, default);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync();
    }

    [Fact]
    public async Task Handle_MissingCaller_ReadsAndWritesNothing()
    {
        _users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns((User?)null);

        var result = await _handler.Handle(new(UserId, [Guid.NewGuid()]), default);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().NotBe(Result.PayGateErrorCode);
        await _repository.DidNotReceiveWithAnyArgs().FindTrackedAsync(default!, default);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Validator_AcceptsOneToOneHundredIds(int count, bool valid)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

        new DismissCalendarSuggestionsCommandValidator().Validate(new DismissCalendarSuggestionsCommand(UserId, ids)).IsValid.Should().Be(valid);
    }
}
