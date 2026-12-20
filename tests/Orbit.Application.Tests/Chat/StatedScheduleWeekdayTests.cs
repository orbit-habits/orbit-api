using System.Text.Json.Nodes;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat;

public sealed class StatedScheduleWeekdayTests
{
    [Theory]
    [InlineData(DayOfWeek.Monday, "monday mondays mon segunda segundas seg 2a 2as 2ª weekday weekdays úteis")]
    [InlineData(DayOfWeek.Tuesday, "tuesday tuesdays tue tues tu terça terças ter 3a 3as 3ª weekday weekdays úteis")]
    [InlineData(DayOfWeek.Wednesday, "wednesday wednesdays wed quarta quartas qua 4a 4as 4ª weekday weekdays úteis")]
    [InlineData(DayOfWeek.Thursday, "thursday thursdays thu thurs th quinta quintas qui 5a 5as 5ª weekday weekdays úteis")]
    [InlineData(DayOfWeek.Friday, "friday fridays fri sexta sextas sex 6a 6as 6ª weekday weekdays úteis")]
    [InlineData(DayOfWeek.Saturday, "saturday saturdays sat sábado sábados sab weekend weekends")]
    [InlineData(DayOfWeek.Sunday, "sunday sundays sun domingo domingos dom weekend weekends")]
    public void EachWrittenFormNamesItsWeekday(DayOfWeek day, string forms)
    {
        foreach (var form in forms.Split(' '))
            StatedSchedule.NamesWeekdayChange($"walk {form}", [], [day]).Should().BeTrue(form);
    }

    [Theory]
    [InlineData("caminhada no fim de semana")]
    [InlineData("caminhada nos fins de semana")]
    public void APortugueseWeekendNamesBothDays(string message) =>
        StatedSchedule.NamesWeekdayChange(message, [], [DayOfWeek.Saturday, DayOfWeek.Sunday]).Should().BeTrue();

    [Theory]
    [InlineData("walk on tuesdays and thursdays", false)]
    [InlineData("no walk on monday, wednesday, friday, saturday and sunday", true)]
    public void ClearedWeekdaysNeedTheAddedDaysByName(string message, bool named) =>
        StatedSchedule.NamesWeekdayChange(message, [DayOfWeek.Tuesday, DayOfWeek.Thursday], []).Should().Be(named);

    [Theory]
    [InlineData("run twice a week")]
    [InlineData("add running 2x per week")]
    [InlineData("correr 2 vezes na semana")]
    [InlineData("every other day")]
    [InlineData("gym on monday")]
    [InlineData("só consigo caminhar de 3a e 5a")]
    [InlineData("lixo seg/qua/sex")]
    [InlineData("read every day")]
    [InlineData("daily reading 21:00")]
    [InlineData("ler todo dia")]
    [InlineData("leitura diariamente")]
    [InlineData("quero ler todos os dias")]
    public void AMessageThatStatesAScheduleNamesIt(string message) =>
        StatedSchedule.NamesSchedule(message).Should().BeTrue();

    [Theory]
    [InlineData("Help me")]
    [InlineData("move my Gym habit to a free evening of this week")]
    [InlineData("walk is now run.. change the name")]
    [InlineData("rename walk to Run")]
    [InlineData("delete my water habit")]
    public void AMessageThatStatesNoScheduleNamesNone(string message) =>
        StatedSchedule.NamesSchedule(message).Should().BeFalse();

    [Fact]
    public void OneNamedDayOfTwoIsNotTheChange() =>
        StatedSchedule.NamesWeekdayChange("walk was great on monday", [], [DayOfWeek.Monday, DayOfWeek.Friday])
            .Should().BeFalse();

    [Fact]
    public void ADayWithoutAValueIsNotStated()
    {
        var fields = StatedSchedule.Fields("walk on monday", false,
            field => field == "days" ? new JsonArray((JsonNode?)null) : null);

        fields.Should().BeEmpty();
    }

    [Fact]
    public void AnExplicitFlexibleFlagWins()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, Guid.NewGuid(), "Walk", FrequencyUnit.Week, 3,
            new DateOnly(2026, 11, 10))).Value;
        var changes = new BulkHabitChanges(HasIsFlexible: true, IsFlexible: true);

        HabitUpdateValidation.ResolveSingleUpdate(habit, changes, habit.NextDueDate).Value.Schedule
            .Should().Be(HabitSchedule.Flexible);
    }

    [Fact]
    public void ADailyChangeWithoutAWeekdayKeepsTheFlexibleWindow()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Flexible, Guid.NewGuid(), "Walk", FrequencyUnit.Week, 3,
            new DateOnly(2026, 11, 10))).Value;
        var changes = new BulkHabitChanges(HasFrequencyUnit: true, FrequencyUnit: FrequencyUnit.Day,
            HasFrequencyQuantity: true, FrequencyQuantity: 1, HasDays: true, Days: []);

        HabitUpdateValidation.ResolveSingleUpdate(habit, changes, habit.NextDueDate).Value.Schedule
            .Should().Be(HabitSchedule.Flexible);
    }
}
