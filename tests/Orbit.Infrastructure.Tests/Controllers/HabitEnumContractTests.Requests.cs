using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Interfaces;
using Orbit.Api.Controllers;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Validators;
using Orbit.Application.Profile.Commands;
using Orbit.Application.Profile.Validators;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Infrastructure.Tests.Controllers;

public partial class HabitEnumContractTests
{
    public static TheoryData<string, string> AcceptedInputs()
    {
        var cases = new TheoryData<string, string>();
        foreach (var type in new[] { typeof(FrequencyUnit), typeof(DayOfWeek) })
        {
            var tokens = Enum.GetNames(type).SelectMany(name => new[]
                { name, name.ToLowerInvariant(), name.ToUpperInvariant(), " " + name + " ", "\u0085" + name + "\u0085" })
                .Select(name => JsonSerializer.Serialize(name))
                .Concat(Enum.GetValues(type).Cast<object>().Select(value => Convert.ToInt32(value).ToString()))
                .Concat(["99", "-1", "2147483647", "-2147483648", "\"0\"", "\"+0001\"", "\" -1 \"", "\"99\"", "\"+0002147483647\"", "\"-0002147483648\"", "\"-000000\""])
                .Concat(type == typeof(FrequencyUnit)
                    ? ["\"dAy\"", "\" Day, wEEk \"", "\"Day,\"", "\"Day,  \""]
                    : ["\"mOnDaY\"", "\" Monday, SUNDAY \"", "\"Monday,\"", "\"Monday,  \""]);
            foreach (var token in tokens)
            {
                if (type == typeof(FrequencyUnit)) cases.Add(token, "[]");
                else cases.Add("\"Day\"", $"[{token}]");
            }
        }
        foreach (var token in new[] { "\"\\u0085+0002147483647\\u3000\"", "\"" + new string('0', 80) + "2147483647\"", "\"-" + new string('0', 80) + "2147483648\"" })
        {
            cases.Add(token, "[]");
            cases.Add("null", $"[{token}]");
        }
        cases.Add("null", "[]");
        cases.Add("null", "null");
        return cases;
    }

    [Theory]
    [InlineData("\"dAy\"", "[\" mOnDaY \"]", true)]
    [InlineData("99", "[]", true)]
    [InlineData("-1", "[]", true)]
    [InlineData("\"Day\"", "[99,-1]", true)]
    [InlineData("\"Week\"", "[\"Monday\"]", false)]
    [InlineData("null", "[]", true)]
    public async Task BoundValues_KeepValidatorAndDomainResults(string frequency, string days, bool valid)
    {
        var json = RequestJson(frequency, days);
        var request = JsonSerializer.Deserialize<HabitsController.CreateHabitRequest>(json, Mvc)!;
        var user = Guid.NewGuid();
        var quantity = request.FrequencyUnit.HasValue ? 1 : (int?)null;
        var unit = request.FrequencyUnit;
        var boundDays = request.Days;
        new CreateHabitCommandValidator().Validate(new CreateHabitCommand(user, request.Title, null, unit, quantity,
            Options: new HabitCommandOptions(Days: boundDays))).IsValid.Should().Be(valid);
        (await new UpdateHabitCommandValidator(Substitute.For<IGenericRepository<Habit>>()).ValidateAsync(new UpdateHabitCommand(user, Guid.NewGuid(), request.Title, null, unit, quantity,
            Options: new UpdateHabitCommandOptions(Days: boundDays)))).IsValid.Should().Be(valid);
        new CreateSubHabitCommandValidator().Validate(new CreateSubHabitCommand(user, Guid.NewGuid(), request.Title, null, unit, quantity,
            Options: new HabitCommandOptions(Days: boundDays))).IsValid.Should().Be(valid);
        new BulkCreateHabitsCommandValidator().Validate(new BulkCreateHabitsCommand(user,
            [new BulkHabitItem(request.Title, null, unit, quantity, Days: boundDays)])).IsValid.Should().BeTrue();
        new ApplyHabitInputValidator().Validate(new ApplyHabitInput(request.Title, null, null, unit, quantity, Days: boundDays))
            .IsValid.Should().Be(valid);
        Habit.Create(new HabitCreateParams(unit is null ? HabitSchedule.OneTime : HabitSchedule.Recurring, user, request.Title, unit, quantity, new DateOnly(2026, 10, 21), Days: boundDays))
            .IsSuccess.Should().Be(valid);
    }

    private static string RequestJson(string frequency, string days) =>
        $$"""{"title":"Demo","frequencyUnit":{{frequency}},"frequencyQuantity":1,"days":{{days}}}""";
}
