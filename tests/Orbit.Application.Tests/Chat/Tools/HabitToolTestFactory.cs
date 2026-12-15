using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

internal static class HabitToolTestFactory
{
    public static Habit CreateHabit(Guid userId, string title) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, userId, title, FrequencyUnit.Day, 1, new DateOnly(2026, 8, 6))).Value;
}
