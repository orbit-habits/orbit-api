using FluentAssertions;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;

namespace Orbit.Application.Tests.Commands.Habits;

public class BulkRestoreHabitsCommandValidatorTests
{
    [Fact]
    public void Validator_RefusesOneOverTheMaximumWhole()
    {
        var validator = new BulkRestoreHabitsCommandValidator();
        var userId = Guid.NewGuid();
        var atMaximum = Enumerable.Range(0, AppConstants.MaxBulkOperationSize).Select(_ => Guid.NewGuid()).ToList();

        validator.Validate(new BulkRestoreHabitsCommand(userId, atMaximum)).IsValid.Should().BeTrue();

        var refused = validator.Validate(new BulkRestoreHabitsCommand(userId, [.. atMaximum, Guid.NewGuid()]));
        refused.Errors.Should().ContainSingle()
            .Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkRestoreHabitLimit);
        validator.Validate(new BulkRestoreHabitsCommand(userId, [])).IsValid.Should().BeFalse();
    }
}
