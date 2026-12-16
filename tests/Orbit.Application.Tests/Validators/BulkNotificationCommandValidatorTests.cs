using FluentAssertions;
using Orbit.Application.Common;
using Orbit.Application.Notifications.Commands;
using Orbit.Application.Notifications.Validators;

namespace Orbit.Application.Tests.Validators;

public class BulkNotificationCommandValidatorTests
{
    private static List<Guid> Ids(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToList();

    [Theory]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(0, false)]
    [InlineData(101, false)]
    public void BothCommands_AcceptOneToOneHundredIds(int count, bool valid)
    {
        var read = new BulkMarkNotificationsReadCommandValidator()
            .Validate(new BulkMarkNotificationsReadCommand(Guid.NewGuid(), Ids(count)));
        var delete = new BulkDeleteNotificationsCommandValidator()
            .Validate(new BulkDeleteNotificationsCommand(Guid.NewGuid(), Ids(count)));

        read.IsValid.Should().Be(valid);
        delete.IsValid.Should().Be(valid);
    }

    [Fact]
    public void OverTheMaximum_ReturnsTheLimitCode()
    {
        var result = new BulkDeleteNotificationsCommandValidator()
            .Validate(new BulkDeleteNotificationsCommand(Guid.NewGuid(), Ids(101)));

        result.Errors.Should().ContainSingle(e => e.ErrorCode == ValidationErrorCodes.BulkNotificationLimit);
    }

    [Fact]
    public void EmptyList_ReturnsTheRequiredCode()
    {
        var result = new BulkMarkNotificationsReadCommandValidator()
            .Validate(new BulkMarkNotificationsReadCommand(Guid.NewGuid(), []));

        result.Errors.Should().Contain(e => e.ErrorCode == ValidationErrorCodes.BulkNotificationIdsRequired);
    }

    [Fact]
    public void EmptyGuid_IsRefused()
    {
        var result = new BulkMarkNotificationsReadCommandValidator()
            .Validate(new BulkMarkNotificationsReadCommand(Guid.NewGuid(), [Guid.Empty]));

        result.IsValid.Should().BeFalse();
    }
}
