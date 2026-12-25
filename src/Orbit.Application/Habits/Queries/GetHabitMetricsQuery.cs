using MediatR;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Habits.Queries;

public record GetHabitMetricsQuery(Guid UserId, Guid HabitId, DateOnly? DateFrom = null, DateOnly? DateTo = null,
    DateOnly? AsOf = null) : IRequest<Result<HabitMetrics>>;

public class GetHabitMetricsQueryHandler(
    IGenericRepository<Habit> habitRepository,
    IGenericRepository<User> userRepository, IUserDateService userDateService) : IRequestHandler<GetHabitMetricsQuery, Result<HabitMetrics>>
{
    public async Task<Result<HabitMetrics>> Handle(GetHabitMetricsQuery request, CancellationToken cancellationToken)
    {
        // TotalCompletions and LastCompletedDate cover the complete habit history. https://github.com/thomasluizon/orbit-tickets/issues/743
        var habits = await habitRepository.FindAsync(
            h => h.Id == request.HabitId && h.UserId == request.UserId, cancellationToken);
        var habit = habits.Count > 0 ? habits[0] : null;
        if (habit is null)
            return Result.Failure<HabitMetrics>(ErrorMessages.HabitNotFound);
        await HabitReadLogs.AttachAsync(habitRepository, habits,
            h => h.Id == request.HabitId && h.UserId == request.UserId, null, null, cancellationToken);

        var user = await userRepository.GetByIdAsync(request.UserId, cancellationToken);
        if (user is null)
            return Result.Failure<HabitMetrics>(ErrorMessages.UserNotFound);

        var userTimeZone = user.TimeZone is not null
            ? TimeZoneInfo.FindSystemTimeZoneById(user.TimeZone)
            : TimeZoneInfo.Utc;
        var today = request.AsOf ?? await userDateService.GetUserTodayAsync(request.UserId, cancellationToken);
        var metrics = HabitMetricsCalculator.Calculate(
            habit,
            today,
            user.WeekStartDay,
            userTimeZone);
        var (period, series) = PeriodAnalyticsCalculator.Calculate([habit],
            new(request.DateFrom ?? today.AddDays(-29), request.DateTo ?? today), userTimeZone, user.WeekStartDay,
            today, HabitStart);
        return Result.Success(metrics with
        {
            HabitId = habit.Id,
            HabitTitle = habit.Title,
            Period = period,
            PeriodSeries = new(series.Granularity, series.Points.Select(p => new PeriodMetricBucket(p.StartDate, p.EndDate, p.Scheduled, p.Completed, p.CompletionRate)).ToList()),
            SourceRevision = Orbit.Application.Chat.ReadRevision.Hash(new
            {
                user.TimeZone,
                user.WeekStartDay,
                habit.Id,
                habit.UpdatedAtUtc,
                Logs = habit.Logs.Where(l => !l.IsDeleted).OrderBy(l => l.Id).Select(l => new { l.Id, l.Date, l.Value, l.UpdatedAtUtc })
            })
        });

        DateOnly HabitStart(Habit owner) => HabitMetricsCalculator.ResolveHabitStartDate(
            owner,
            owner.Logs.Select(log => new HabitMetricLog(log.HabitId, log.Date, log.Value, log.IsDeleted)).ToList(),
            user.WeekStartDay,
            userTimeZone);
    }
}
