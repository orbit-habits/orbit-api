using FluentAssertions;
using Orbit.Application.Common;
using Orbit.Application.Goals.Commands;
using Orbit.Application.Goals.Validators;

namespace Orbit.Application.Tests.Validators;

public class BulkGoalCommandValidatorTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static IEnumerable<(string Name, Func<int, FluentValidation.Results.ValidationResult> Validate)> Validators() =>
    [
        ("create", n => new BulkCreateGoalsCommandValidator().Validate(new BulkCreateGoalsCommand(UserId,
            Enumerable.Range(0, n).Select(_ => new BulkGoalCreateItem("Goal", null, 1, "km")).ToList()))),
        ("update", n => new BulkUpdateGoalsCommandValidator().Validate(new BulkUpdateGoalsCommand(UserId,
            Enumerable.Range(0, n).Select(_ => new BulkGoalUpdateItem(Guid.NewGuid(), Title: "Goal")).ToList()))),
        ("delete", n => new BulkDeleteGoalsCommandValidator().Validate(new BulkDeleteGoalsCommand(UserId,
            Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList()))),
        ("restore", n => new BulkRestoreGoalsCommandValidator().Validate(new BulkRestoreGoalsCommand(UserId,
            Enumerable.Range(0, n).Select(_ => Guid.NewGuid()).ToList())))
    ];

    public static TheoryData<string> Names => new(Validators().Select(v => v.Name));

    [Theory]
    [MemberData(nameof(Names))]
    public void OneHundredItemsPass(string name) =>
        Validators().Single(v => v.Name == name).Validate(100).IsValid.Should().BeTrue();

    [Theory]
    [MemberData(nameof(Names))]
    public void OneHundredAndOneItemsAreRefusedWhole(string name)
    {
        var result = Validators().Single(v => v.Name == name).Validate(101);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.BulkGoalLimit);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void AnEmptyListIsRefused(string name)
    {
        var result = Validators().Single(v => v.Name == name).Validate(0);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorCode == ValidationErrorCodes.BulkItemsRequired);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("restore")]
    public void AnEmptyGoalIdIsRefused(string name)
    {
        var ids = new[] { Guid.NewGuid(), Guid.Empty };
        var result = name == "delete"
            ? new BulkDeleteGoalsCommandValidator().Validate(new BulkDeleteGoalsCommand(UserId, ids))
            : new BulkRestoreGoalsCommandValidator().Validate(new BulkRestoreGoalsCommand(UserId, ids));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be(ValidationErrorCodes.GoalIdRequired);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(101)]
    [InlineData(400)]
    public void ReorderGoals_AcceptsEveryGoalOfTheAccount(int count)
    {
        var positions = Enumerable.Range(0, count).Select(i => new GoalPositionUpdate(Guid.NewGuid(), i)).ToList();

        new ReorderGoalsCommandValidator().Validate(new ReorderGoalsCommand(UserId, positions)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void ReorderGoals_RefusesAnEmptyList() =>
        new ReorderGoalsCommandValidator().Validate(new ReorderGoalsCommand(UserId, [])).IsValid.Should().BeFalse();
}
