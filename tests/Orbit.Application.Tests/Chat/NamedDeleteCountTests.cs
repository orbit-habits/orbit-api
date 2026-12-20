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
    [InlineData("Reading", null, "delete one of my Water - 710ml habits", "now get rid of all 3 Reading habits")]
    [InlineData("Water - 710ml", 1, "clean up Water - 710ml", "delete one of them")]
    [InlineData("Water - 710ml", 2, "clean up Water - 710ml", "delete two of them")]
    [InlineData("Water - 710ml", 2, "show me my Reading habits", "clean up Water - 710ml", "delete two of them", "first 4 Reading")]
    [InlineData("Reading", null, "show me my Reading habits", "clean up Water - 710ml", "delete two of them", "first 4 Reading")]
    [InlineData("Reading", null, "show me my Reading habits", "delete two of my Water - 710ml habits",
        "now get rid of the Reading ones")]
    [InlineData("Reading", 1, "keep my newest Reading habit, delete one of the others")]
    [InlineData("Reading", null, "show me my Reading habits")]
    [InlineData("Reading", null, "delete two of them")]
    [InlineData("Reading", null, "delete two Reading habits", "no, delete them all")]
    public void ACountLimitsOnlyTheTitlesThatTheMessagesName(string title, int? expected, params string[] messages)
    {
        var limits = NamedDeleteCount.Limited(messages, [SameTitle(title)], [title, "Water - 710ml"]);

        limits.Should().NotBeNull();
        (limits.TryGetValue(title, out var count) ? count : (int?)null).Should().Be(expected);
    }

    public static TheoryData<string[], string[], Dictionary<string, int>> PerTitleCases() => new()
    {
        { ["delete 2 Water and all Gym habits"], ["Water", "Gym"], new() { ["Water"] = 2 } },
        { ["delete 1 Water and 1 Gym"], ["Water", "Gym"], new() { ["Water"] = 1, ["Gym"] = 1 } },
        { ["delete 2 Water and rename Gym"], ["Water", "Gym"], new() { ["Water"] = 2 } },
        { ["delete 2 Water, delete 3 Water"], ["Water", "Gym"], new() { ["Water"] = 5 } },
        { ["keep my newest Reading habit, delete one of the others"], ["Reading", "Gym"], new() { ["Reading"] = 1 } },
        { ["clean up Water - 710ml", "delete two of them"], ["Water - 710ml", "Gym"], new() { ["Water - 710ml"] = 2 } },
        { ["apaga 1 Water e 2 Gym"], ["Water", "Gym"], new() { ["Water"] = 1, ["Gym"] = 2 } },
        { ["delete 2 Water - 710ml and 1 Gym"], ["Water", "Water - 710ml", "Gym", "?"], new() { ["Water"] = 2, ["Water - 710ml"] = 2, ["Gym"] = 1 } },
        { ["tira quatro Water e um Gym"], ["Water", "Gym"], new() { ["Water"] = 4, ["Gym"] = 1 } },
        { ["delete 1 Walk and 2 Gym"], ["Water", "Gym"], new() { ["Gym"] = 2 } },
        { ["I have repeated Water - 710ml habits. Delete two and rename the other four to Water - 1.18L"], ["Water", "Water - 710ml"], new() { ["Water"] = 2, ["Water - 710ml"] = 2 } },
        { ["delete two of my Water - 710ml, i already said so"], ["Water - 710ml", "Read"], new() { ["Water - 710ml"] = 2 } },
        { ["delete 1 of the Water habits and 2 of my Gym habits"], ["Water", "Gym"], new() { ["Water"] = 1, ["Gym"] = 2 } },
        { ["apaga 2 dos meus habitos Water"], ["Water", "Gym"], new() { ["Water"] = 2 } },
        { ["delete 2 Gymnastics habits, keep Gym"], ["Gym"], new() { ["Gym"] = 2 } },
        { ["delete 1 Water", "now get rid of all my Water habits"], ["Water"], new() },
        { ["get rid of two Water habits"], ["Water"], new() { ["Water"] = 2 } }
    };

    [Theory]
    [MemberData(nameof(PerTitleCases))]
    public void EachTitleTakesTheDeleteCountNearestBeforeIt(string[] messages, string[] titles,
        Dictionary<string, int> expected) =>
        NamedDeleteCount.Limited(messages, [], titles).Should().Equal(expected);

    [Fact]
    public void ACountLimitsAGroupTitleThatTheTitlesDoNotHold()
    {
        var limits = NamedDeleteCount.Limited(["delete one of my Reading habits"], [SameTitle("Reading")], []);

        limits.Should().Equal(new Dictionary<string, int> { ["Reading"] = 1 });
    }

    private static Habit[] SameTitle(string title)
    {
        var userId = Guid.NewGuid();
        return [.. Enumerable.Range(0, 3).Select(_ => Habit.Create(new(HabitSchedule.Recurring,
            userId, title, FrequencyUnit.Day, 1, new DateOnly(2026, 12, 17))).Value)];
    }
}
