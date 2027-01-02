using FluentAssertions;
using Orbit.Application.Auth.Commands;
using Orbit.Application.Auth.Validators;

namespace Orbit.Application.Tests.Validators;

public class LogoutAllSessionsCommandValidatorTests
{
    private readonly LogoutAllSessionsCommandValidator _validator = new();

    [Fact]
    public void Validate_WithUserId_Passes()
    {
        var result = _validator.Validate(new LogoutAllSessionsCommand(Guid.NewGuid(), Guid.NewGuid()));
        result.IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(2000, true)]
    [InlineData(2001, false)]
    public void Validate_UsesThePushRegistrationEndpointLimit(int length, bool valid)
    {
        var command = new LogoutAllSessionsCommand(Guid.NewGuid(), Guid.NewGuid(), true, new string('a', length));
        _validator.Validate(command).IsValid.Should().Be(valid);
    }

    [Fact]
    public void Validate_EmptyCallerSessionId_Fails()
    {
        var result = _validator.Validate(new LogoutAllSessionsCommand(Guid.NewGuid(), Guid.Empty));
        result.Errors.Should().ContainSingle().Which.PropertyName.Should().Be("CallerSessionId");
    }

    [Fact]
    public void Validate_EmptyUserId_Fails()
    {
        var result = _validator.Validate(new LogoutAllSessionsCommand(Guid.Empty, Guid.NewGuid()));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle()
            .Which.PropertyName.Should().Be("UserId");
    }
}
