using System.Linq.Expressions;
using FluentAssertions;
using FluentValidation.TestHelper;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Profile.Commands;
using Orbit.Application.Profile.Validators;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Commands.Profile;

public class SetShowGeneralOnTodayCommandHandlerTests
{
    private readonly IGenericRepository<User> _userRepo = Substitute.For<IGenericRepository<User>>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly SetShowGeneralOnTodayCommandHandler _handler;
    private static readonly Guid UserId = Guid.NewGuid();

    public SetShowGeneralOnTodayCommandHandlerTests() => _handler = new SetShowGeneralOnTodayCommandHandler(_userRepo, _unitOfWork);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_StoresChoiceAndSavesOnce(bool enabled)
    {
        var user = User.Create("Test User", "test@example.com").Value;
        _userRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<User, bool>>>(),
            Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
            Arg.Any<CancellationToken>()).Returns(user);

        var result = await _handler.Handle(new SetShowGeneralOnTodayCommand(UserId, enabled), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        user.ShowGeneralOnToday.Should().Be(enabled);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ImportKeepsAnExplicitChoice()
    {
        var user = User.Create("Test User", "test@example.com").Value;
        user.SetShowGeneralOnToday(false);
        _userRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<User, bool>>>(),
            Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
            Arg.Any<CancellationToken>()).Returns(user);

        var result = await _handler.Handle(new SetShowGeneralOnTodayCommand(UserId, true, OnlyIfUnset: true), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        user.ShowGeneralOnToday.Should().BeFalse();
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_UnknownUserReturnsUserNotFoundWithoutSaving()
    {
        _userRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<User, bool>>>(),
            Arg.Any<Func<IQueryable<User>, IQueryable<User>>?>(),
            Arg.Any<CancellationToken>()).Returns((User?)null);

        var result = await _handler.Handle(new SetShowGeneralOnTodayCommand(UserId, true), CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ErrorMessages.UserNotFound.Message);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Validator_RejectsAnEmptyUser() =>
        new SetShowGeneralOnTodayCommandValidator().TestValidate(new SetShowGeneralOnTodayCommand(Guid.Empty, true))
            .ShouldHaveValidationErrorFor(x => x.UserId);
}
