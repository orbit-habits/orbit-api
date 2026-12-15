using FluentAssertions;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Domain.Tests.Entities;

public class StreakFreezeTests
{
    [Fact]
    public void Create_ValidValues_SetsRepairDate()
    {
        var userId = Guid.NewGuid();
        var date = new DateOnly(2026, 8, 21);
        var before = DateTime.UtcNow;

        var freeze = StreakFreeze.Create(userId, date, StreakFreezeOrigin.Automatic);

        var after = DateTime.UtcNow;
        freeze.UserId.Should().Be(userId);
        freeze.UsedOnDate.Should().Be(date);
        freeze.CreatedAtUtc.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        freeze.Id.Should().NotBeEmpty();
        freeze.Origin.Should().Be(StreakFreezeOrigin.Automatic);
    }

    [Fact]
    public void Create_EmptyUserId_Throws()
    {
        var act = () => StreakFreeze.Create(Guid.Empty, new DateOnly(2026, 8, 21), StreakFreezeOrigin.Manual);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Create_MissingDate_Throws()
    {
        var act = () => StreakFreeze.Create(Guid.NewGuid(), DateOnly.MinValue, StreakFreezeOrigin.Manual);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Create_DifferentInstances_HaveDifferentIds()
    {
        var userId = Guid.NewGuid();
        var date = new DateOnly(2026, 8, 21);

        var first = StreakFreeze.Create(userId, date, StreakFreezeOrigin.Manual);
        var second = StreakFreeze.Create(userId, date, StreakFreezeOrigin.Manual);

        first.Id.Should().NotBe(second.Id);
    }

    [Fact]
    public void Create_InvalidOrigin_Throws()
    {
        var act = () => StreakFreeze.Create(Guid.NewGuid(), new DateOnly(2026, 8, 21),
            (StreakFreezeOrigin)999);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void CreateGap_RecordsManualOrigin()
    {
        var today = new DateOnly(2026, 8, 22);

        var result = StreakFreeze.CreateGap(Guid.NewGuid(), [today.AddDays(-1)], today);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().OnlyContain(freeze => freeze.Origin == StreakFreezeOrigin.Manual);
    }
}
