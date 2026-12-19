using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class NamedDeleteCountTests
{
    [Theory]
    [InlineData("delete two of them", 2)]
    [InlineData("keep the first 4, that means delete the last 2", 2)]
    [InlineData("ja respondi, isso significa q é pra excluir os 2 ultimos", 2)]
    [InlineData("eu falei: apaga os dois últimos", 2)]
    [InlineData("to com 7 na lista, tira dois e bota 1.18L nos outros", 2)]
    [InlineData("delete 2 water and 3 gym", 5)]
    [InlineData("delete 2 water, delete 3 gym", 5)]
    [InlineData("delete my walk and delete 2 water", null)]
    [InlineData("delete them all", null)]
    [InlineData("don't delete 2 of them", null)]
    [InlineData("delete the 2nd one", null)]
    [InlineData("delete 710ml water", null)]
    [InlineData("delete 2 710ml water habits", null)]
    [InlineData("os 2 ultimos vc apaga, os 4 primeiros vc renomeia", null)]
    [InlineData("first 4", null)]
    public void TheCountRightAfterADeleteWordIsTheNamedCount(string message, int? count) =>
        NamedDeleteCount.Of([message]).Should().Be(count);

    [Theory]
    [InlineData(2, "delete two of them", "first 4")]
    [InlineData(1, "delete two of them", "now delete one of them")]
    [InlineData(null, "delete two of them", "no, delete them all")]
    public void TheNewestMessageWithADeleteWordNamesTheCount(int? count, params string[] messages) =>
        NamedDeleteCount.Of(messages).Should().Be(count);

    [Theory]
    [InlineData("delete one", 1)]
    [InlineData("apaga dois", 2)]
    [InlineData("remove three", 3)]
    [InlineData("exclui quatro", 4)]
    [InlineData("drop five", 5)]
    [InlineData("deleta seis", 6)]
    [InlineData("erase seven", 7)]
    [InlineData("remova oito", 8)]
    [InlineData("delete nine", 9)]
    [InlineData("tirar dez", 10)]
    public void ANumberWordIsReadAsItsNumber(string message, int count) =>
        NamedDeleteCount.Of([message]).Should().Be(count);

    [Theory]
    [InlineData("Reading", false, "delete one of my Water - 710ml habits", "now get rid of all 3 Reading habits")]
    [InlineData("Water - 710ml", true, "clean up Water - 710ml", "delete one of them")]
    [InlineData("Reading", false, "show me my Reading habits", "delete two of my Water - 710ml habits",
        "now get rid of the Reading ones")]
    [InlineData("Reading", true, "keep my newest Reading habit, delete one of the others")]
    [InlineData("Reading", false, "show me my Reading habits")]
    public void ACountLimitsOnlyTheTitlesThatTheMessagesName(string title, bool limited, params string[] messages)
    {
        var group = SameTitle(title);

        var groups = NamedDeleteCount.Limited(messages, [group], [title, "Water - 710ml"]);

        groups.Should().Equal(limited ? [group] : []);
    }

    [Fact]
    public void ACountLimitsAGroupTitleThatTheTitlesDoNotHold()
    {
        var group = SameTitle("Reading");

        var groups = NamedDeleteCount.Limited(["delete one of my Reading habits"], [group], []);

        groups.Should().Equal([group]);
    }

    private static Habit[] SameTitle(string title)
    {
        var userId = Guid.NewGuid();
        return [.. Enumerable.Range(0, 3).Select(_ => Habit.Create(new(HabitSchedule.Recurring,
            userId, title, FrequencyUnit.Day, 1, new DateOnly(2026, 12, 17))).Value)];
    }
}
