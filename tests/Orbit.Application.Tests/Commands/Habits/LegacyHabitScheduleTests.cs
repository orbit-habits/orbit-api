using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Common;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Commands.Habits;

public class LegacyHabitScheduleTests
{
    [Theory]
    [InlineData(false, false, null, null, HabitSchedule.OneTime)]
    [InlineData(false, false, FrequencyUnit.Day, 1, HabitSchedule.Recurring)]
    [InlineData(false, true, FrequencyUnit.Week, 3, HabitSchedule.Flexible)]
    [InlineData(true, false, null, null, HabitSchedule.General)]
    public void Resolve_PreservesTheFourLegacySchedules(bool general, bool flexible,
        FrequencyUnit? unit, int? quantity, HabitSchedule expected)
    {
        var result = LegacyHabitSchedule.Resolve(general, flexible, unit, quantity);
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData(true, false, FrequencyUnit.Day, 1, false, false, "GENERAL_HABIT_HAS_FREQUENCY")]
    [InlineData(true, false, null, null, true, false, "GENERAL_HABIT_IS_BAD")]
    [InlineData(false, true, null, null, false, false, "FLEXIBLE_NEEDS_FREQUENCY_UNIT")]
    [InlineData(false, true, FrequencyUnit.Day, 1, false, true, "FLEXIBLE_HAS_DAYS")]
    [InlineData(true, true, null, null, false, false, "FLEXIBLE_NEEDS_FREQUENCY_UNIT")]
    [InlineData(true, true, FrequencyUnit.Day, 1, false, false, "GENERAL_HABIT_HAS_FREQUENCY")]
    public void Resolve_RejectsInvalidFlagsWithExistingCodes(bool general, bool flexible,
        FrequencyUnit? unit, int? quantity, bool bad, bool hasDays, string expected)
    {
        var result = LegacyHabitSchedule.Resolve(general, flexible, unit, quantity, bad,
            hasDays ? [DayOfWeek.Friday] : null);
        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(expected);
    }

    [Fact]
    public void ModelInputAndToolDefinitions_StateTheWeekdayShapeThatResolves()
    {
        using var pipeline = new ChatToolPipeline();
        var mediator = pipeline.Mediator;
        var dates = Substitute.For<IUserDateService>();
        var bulk = new BulkCreateHabitsTool(mediator);
        IAiTool[] writes = [bulk, new CreateHabitTool(dates, mediator), new CreateSubHabitTool(mediator), new BulkUpdateHabitsTool(mediator)];

        writes.Should().OnlyContain(tool => tool.Description.Contains(HabitModelInstructions.ScheduleShape));
        HabitModelInstructions.All.Should().Contain(HabitModelInstructions.ScheduleShape).And.Contain(HabitModelInstructions.TimesAndReminders);
        JsonSerializer.SerializeToElement(bulk.GetParameterSchema()).GetProperty("properties").GetProperty("habits")
            .GetProperty("items").GetProperty("properties").GetProperty("days").GetProperty("description").GetString()
            .Should().Be(HabitModelInstructions.WeekdayShape);
        LegacyHabitSchedule.Resolve(false, false, FrequencyUnit.Day, 1,
            days: [DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday]).Value.Should().Be(HabitSchedule.Recurring);
        LegacyHabitSchedule.Resolve(false, false, FrequencyUnit.Week, 3, days: [DayOfWeek.Monday])
            .ErrorCode.Should().Be(DomainErrors.DaysRequireQuantityOne.Code);
    }

    [Fact]
    public void Resolve_DaysStillRequireEveryOneDay()
    {
        LegacyHabitSchedule.Resolve(false, false, FrequencyUnit.Day, 2, days: [DayOfWeek.Friday])
            .ErrorCode.Should().Be(DomainErrors.DaysRequireQuantityOne.Code);
    }
}
