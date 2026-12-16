using FluentAssertions;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;

namespace Orbit.Application.Tests.Validators;

public class BulkCreateHabitsTreeLimitTests
{
    private static BulkHabitItem Node(IReadOnlyList<BulkHabitItem>? children = null) => new("Read", null, null, null, SubHabits: children);

    [Fact]
    public void TwentyOneChildrenUnderNestedNode_IsRejected()
    {
        var root = Node([Node(Enumerable.Range(0, 21).Select(_ => Node()).ToArray())]);
        new BulkCreateHabitsCommandValidator().Validate(new BulkCreateHabitsCommand(Guid.NewGuid(), [root])).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public void TotalAcrossAllRoots_IncludesEveryDescendant(int count, bool valid)
    {
        var roots = new List<BulkHabitItem>();
        var remaining = count;
        while (remaining > 0)
        {
            remaining--;
            var children = new List<BulkHabitItem>();
            while (remaining > 0 && children.Count < 20)
            {
                remaining--;
                var leaves = Math.Min(remaining, 20);
                remaining -= leaves;
                children.Add(Node(Enumerable.Range(0, leaves).Select(_ => Node()).ToArray()));
            }
            roots.Add(Node(children));
        }
        var result = new BulkCreateHabitsCommandValidator().Validate(new BulkCreateHabitsCommand(Guid.NewGuid(), roots));
        result.IsValid.Should().Be(valid);
        if (!valid)
            result.Errors[0].ErrorCode.Should().Be(ValidationErrorCodes.BulkCreateNodeLimit);
    }

    [Fact]
    public void EightyRootsWithOneChildEach_ArePassed()
    {
        var roots = Enumerable.Range(0, 80).Select(_ => Node([Node()])).ToArray();
        new BulkCreateHabitsCommandValidator().Validate(new BulkCreateHabitsCommand(Guid.NewGuid(), roots)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void HundredAndOneRoots_AreRefusedWholeWithTheRootLimitCode()
    {
        var roots = Enumerable.Range(0, 101).Select(_ => Node()).ToArray();
        var result = new BulkCreateHabitsCommandValidator().Validate(new BulkCreateHabitsCommand(Guid.NewGuid(), roots));
        result.IsValid.Should().BeFalse();
        result.Errors[0].ErrorCode.Should().Be(ValidationErrorCodes.BulkCreateLimit);
    }
}
