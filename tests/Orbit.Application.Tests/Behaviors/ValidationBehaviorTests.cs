using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Behaviors;

namespace Orbit.Application.Tests.Behaviors;

public record ValidationTestRequest(string Name) : IRequest<string>;

public class ValidationBehaviorTests
{
    private readonly RequestHandlerDelegate<string> _next = Substitute.For<RequestHandlerDelegate<string>>();

    public ValidationBehaviorTests()
    {
        _next.Invoke().Returns("success");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_RequestToken_ReachesContinuation(bool hasValidator)
    {
        using var cancellation = new CancellationTokenSource();
        var validator = Substitute.For<IValidator<ValidationTestRequest>>();
        validator.ValidateAsync(Arg.Any<ValidationContext<ValidationTestRequest>>(), cancellation.Token)
            .Returns(new ValidationResult());
        var behavior = new ValidationBehavior<ValidationTestRequest, string>(hasValidator ? [validator] : []);
        var observed = CancellationToken.None;
        Task<string> Next(CancellationToken token)
        {
            observed = token;
            return Task.FromResult("success");
        }

        var result = await behavior.Handle(new ValidationTestRequest("valid"), Next, cancellation.Token);

        result.Should().Be("success");
        observed.Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task Handle_MultipleFailures_ThrowsAllErrors()
    {
        var validator1 = Substitute.For<IValidator<ValidationTestRequest>>();
        validator1.ValidateAsync(Arg.Any<ValidationContext<ValidationTestRequest>>(), Arg.Any<CancellationToken>())
            .Returns(new ValidationResult(new[]
            {
                new ValidationFailure("Name", "Name is required")
            }));

        var validator2 = Substitute.For<IValidator<ValidationTestRequest>>();
        validator2.ValidateAsync(Arg.Any<ValidationContext<ValidationTestRequest>>(), Arg.Any<CancellationToken>())
            .Returns(new ValidationResult(new[]
            {
                new ValidationFailure("Name", "Name is too short")
            }));

        var behavior = new ValidationBehavior<ValidationTestRequest, string>(new[] { validator1, validator2 });
        var request = new ValidationTestRequest("");

        var act = () => behavior.Handle(request, _next, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<ValidationException>();
        ex.Which.Errors.Should().HaveCount(2);
        await _next.DidNotReceive().Invoke();
    }
}
