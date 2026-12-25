using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Validators;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Commands.Chat;

public sealed partial class ChatWriteHoldHandlerTests
{
    private static JsonElement GateEightCapture(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "GateEight", name + ".json")));
        return document.RootElement.Clone();
    }

    [Fact]
    public void GateEight_TypedAvoidGuardPreservesExplicitCadenceAndTemporaryTasks()
    {
        var arguments = JsonSerializer.SerializeToElement(new
        {
            habits = new object[]
            {
                new { title = "Drinking soda", is_bad_habit = true, frequency_unit = "Week", frequency_quantity = 2, is_flexible = true },
                new { title = "Stop multivitamins", is_bad_habit = false, frequency_unit = "OneTime", due_date = "2026-10-27" }
            }
        });
        new HabitProposalValidator().Validate(new HabitProposal(string.Empty, arguments)).IsValid.Should().BeTrue();
        Habit.Create(new HabitCreateParams(HabitSchedule.General, _userId, "Smoking", null, null,
            GateSevenToday, IsBadHabit: true)).ErrorCode.Should().Be(DomainErrors.GeneralHabitIsBadHabit.Code);
    }
}
