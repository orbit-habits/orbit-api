using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public partial class CreateHabitToolTests
{
    [Theory]
    [InlineData("""{"title":"Smoking","frequency_unit":"Day","frequency_quantity":1,"is_bad_habit":true}""", true)]
    [InlineData("""{"title":"Smoking","frequency_unit":"Day","frequency_quantity":1,"is_bad_habit":true,"slip_alert_enabled":false}""", false)]
    [InlineData("""{"title":"Running","frequency_unit":"Day","frequency_quantity":1}""", false)]
    [InlineData("""{"title":"Running","frequency_unit":"Day","frequency_quantity":1,"slip_alert_enabled":true}""", true)]
    public async Task SlipAlert_DefaultsToTheBadHabitFlagAndKeepsAnExplicitChoice(string json, bool expected)
    {
        var added = new List<Habit>();
        _habitRepo.AddAsync(Arg.Do<Habit>(added.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        (await Execute(json)).Success.Should().BeTrue();

        added.Single().SlipAlertEnabled.Should().Be(expected);
    }
}
