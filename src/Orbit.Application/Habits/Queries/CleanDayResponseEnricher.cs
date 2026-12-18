using Orbit.Application.Habits.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Habits.Queries;

internal static class CleanDayResponseEnricher
{
    public static async Task<IReadOnlyList<HabitScheduleItem>> EnrichAsync(IReadOnlyList<HabitScheduleItem> items,
        Guid userId, IGenericRepository<Habit> habitRepository, IUserDateService userDateService, CancellationToken ct)
    {
        if (!items.Any(item => item.IsBadHabit || HasBadDescendant(item.Children)))
            return items;

        var today = await userDateService.GetUserTodayAsync(userId, ct);
        var cleanDays = await HabitCleanDays.LoadAsync(habitRepository, userId, today, ct);
        int? Find(Guid id) => cleanDays.TryGetValue(id, out var days) ? days : null;
        HabitScheduleChildItem Enrich(HabitScheduleChildItem child) => child with
        {
            CleanDays = Find(child.Id),
            Children = child.Children.Select(Enrich).ToList()
        };
        return items.Select(item => item with
        {
            CleanDays = Find(item.Id),
            Children = item.Children.Select(Enrich).ToList()
        }).ToList();
    }

    private static bool HasBadDescendant(IReadOnlyList<HabitScheduleChildItem> children) =>
        children.Any(child => child.IsBadHabit || HasBadDescendant(child.Children));
}
