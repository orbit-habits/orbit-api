using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// Creates that lost the part of the day that the person said, in the must-pass run on api 84b98546c
/// (thomasluizon/orbit-tickets#2887).
/// </summary>
public sealed class ChangeListTimeOfDayTests
{
    [Fact]
    public void TheRecordedCreateKeepsItsMorningTimeAsRequested()
    {
        var habit = Keep("bulk_create_habits", """
            {"orbit_write_complete":true,"orbit_dismissed_offer_keys":[],"parent_habit_id":null,"habits":[
            {"suggested_fields":["emoji","due_time","reminder_enabled","reminder_times"],"title":"Tomar vitaminas",
            "emoji":"💊","frequency_unit":"Day","frequency_quantity":1,"due_time":"08:00","is_bad_habit":false,
            "is_general":false,"is_flexible":false,"reminder_enabled":true,"reminder_times":[15]}]}
            """, "vitaminas de manha, diario").GetProperty("habits")[0];

        habit.GetProperty("due_time").GetString().Should().Be("08:00");
        habit.GetProperty("suggested_fields").EnumerateArray().Select(field => field.GetString())
            .Should().Equal("emoji", "reminder_enabled", "reminder_times");
    }

    [Theory]
    [InlineData("08:00", "take vitamins every morning")]
    [InlineData("08:00", "vitamins daily in the morning")]
    [InlineData("08:00", "add my vitamins.. each morning")]
    [InlineData("08:00", "i need to take vitamins first thing in the morning every day")]
    [InlineData("08:00", "morning vitamins, every day")]
    [InlineData("08:00", "tomar vitamina todo dia de manhã")]
    [InlineData("08:00", "vitaminas de manha, diario")]
    [InlineData("08:00", "cria habito vitamina .. toda manhã")]
    [InlineData("08:00", "todo dia cedo preciso tomar minhas vitaminas, anota")]
    [InlineData("08:00", "bota vitamina de manhãzinha todos os dias")]
    [InlineData("08:00", "adiciona vitamina pela manhã, diariamente")]
    [InlineData("17:00", "walk the dog every day late afternoon")]
    [InlineData("17:00", "daily dog walk.. end of the afternoon")]
    [InlineData("17:00", "add: take the dog out each day, late in the afternoon")]
    [InlineData("17:00", "every day around the end of the afternoon i walk my dog, track it")]
    [InlineData("17:00", "dog walk, late afternoons, daily")]
    [InlineData("17:00", "passear com o cachorro todo dia no final da tarde")]
    [InlineData("17:00", "cachorro .. todo dia .. fim de tarde")]
    [InlineData("17:00", "cria passeio do cachorro diario, no finzinho da tarde")]
    [InlineData("17:00", "todo dia no fim da tarde levo o cachorro pra andar, coloca ai")]
    [InlineData("17:00", "adiciona levar o cachorro, todos os dias, final da tarde")]
    [InlineData("17:00", "passear cachorro diariamente fim da tarde pf")]
    public void EveryMeasuredPhrasingKeepsItsTime(string time, string message) =>
        Suggested(time, message).Should().Be(0);

    [Theory]
    [InlineData("17:00", "walk the dog every day")]
    [InlineData("17:00", "walk the dog in the morning")]
    [InlineData("08:00", "build my morning routine")]
    [InlineData("20:00", "say good night to mom")]
    [InlineData("17:00", "vou dormir mais tarde")]
    [InlineData("08:00", "dormir todo dia cedo")]
    [InlineData("08:00", "passear com o cachorro amanhã")]
    public void ATimeThatTheMessageDoesNotNameStaysSuggested(string time, string message) =>
        Suggested(time, message).Should().Be(1);

    [Theory]
    [InlineData("stretch every morning", "05:00", 0)]
    [InlineData("stretch every morning", "11:59", 0)]
    [InlineData("stretch every morning", "08:00:00", 0)]
    [InlineData("stretch every morning", "04:59", 1)]
    [InlineData("stretch every morning", "12:00", 1)]
    [InlineData("lunch walk at noon every day", "12:00", 0)]
    [InlineData("walk the dog every afternoon", "15:00", 0)]
    [InlineData("read every evening", "20:00", 0)]
    public void OnlyATimeInsideThePartOfTheDayIsRequested(string message, string time, int suggested) =>
        Suggested(time, message).Should().Be(suggested);

    [Fact]
    public void AnUpdateTimeStaysSuggested() =>
        Keep("update_habit", """{"due_time":"08:00","suggested_fields":["due_time"]}""", "move it to the morning")
            .GetProperty("suggested_fields").GetArrayLength().Should().Be(1);

    [Fact]
    public void ASentTimeDecidesOverASuggestedValue() =>
        Keep("create_habit", """{"due_time":"08:00","suggested_fields":{"due_time":"21:00"}}""", "stretch every morning")
            .GetProperty("suggested_fields").TryGetProperty("due_time", out _).Should().BeFalse();

    [Fact]
    public void ASuggestedTimeInsideThePartOfTheDayIsRequested() =>
        Keep("bulk_create_habits", """{"habits":[{"suggested_fields":{"due_time":"08:30"}},{"suggested_fields":{"due_time":"08:30"}}]}""",
            "stretch and journal every morning").GetProperty("habits").EnumerateArray()
            .Select(habit => habit.TryGetProperty("due_time", out var due) ? due.GetString() : null)
            .Should().Equal("08:30", "08:30");

    [Fact]
    public void TimesInTwoNestedPlacesOfOneCallAreBothRequested() =>
        Keep("create_habit", """{"habit":{"due_time":"08:00","suggested_fields":["due_time"]},"sub_habits":[{"due_time":"09:00","suggested_fields":["due_time"]}]}""",
            "stretch every morning").GetRawText().Should().NotContain("[\"due_time\"]");

    [Theory]
    [InlineData("""{"title":"Read"}""", "read a book")]
    [InlineData("""{"title":"Read","due_time":"09:30"}""", "read every morning")]
    public void ACallWithNothingToKeepComesBackAsSent(string arguments, string message)
    {
        var call = Call("create_habit", arguments);

        ProactiveProposal.KeepRequestedSchedule(call, message).Should().BeSameAs(call);
    }

    private static int Suggested(string time, string message) =>
        Keep("create_habit", $$"""{"due_time":"{{time}}","suggested_fields":["due_time"]}""", message)
            .GetProperty("suggested_fields").GetArrayLength();

    private static AiToolCall Call(string operation, string arguments) =>
        new(operation, "call", JsonDocument.Parse(arguments).RootElement.Clone());

    private static JsonElement Keep(string operation, string arguments, string message) =>
        ProactiveProposal.KeepRequestedSchedule(Call(operation, arguments), message).Args;
}
