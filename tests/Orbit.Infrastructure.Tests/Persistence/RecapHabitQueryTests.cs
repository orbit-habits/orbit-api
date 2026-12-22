using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Gamification;
using Orbit.Application.Gamification.Queries;
using Orbit.Application.Habits.Queries;
using Orbit.Application.Habits.Services;
using Orbit.Application.Referrals.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class RecapHabitQueryTests
{
    [Theory]
    [InlineData("America/Sao_Paulo", "month")]
    [InlineData("Pacific/Kiritimati", "week")]
    [InlineData("Europe/Berlin", "year")]
    public async Task ClosedRecap_ExcludesEarlierDeletionsAtLocalPeriodBoundary(string timeZoneId, string period)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var context = factory.Context;
        var dateFrom = new DateOnly(2026, period == "year" ? 1 : 6, 1);
        var dateTo = period switch
        {
            "year" => new DateOnly(2026, 12, 31),
            "week" => dateFrom.AddDays(6),
            _ => dateFrom.AddMonths(1).AddDays(-1)
        };
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var boundaryUtc = TimeZoneInfo.ConvertTimeToUtc(dateFrom.ToDateTime(TimeOnly.MinValue), timeZone);
        var user = User.Create("Recap User", $"recap-{Guid.NewGuid():N}@example.com").Value;
        user.SetTimeZone(timeZoneId).IsSuccess.Should().BeTrue();
        typeof(User).GetProperty(nameof(User.CreatedAtUtc))!.SetValue(user,
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        context.Users.Add(user);

        Habit CreateHabit()
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Habit",
                FrequencyUnit.Day, 1, DueDate: dateFrom,
                CreatedAtUtc: boundaryUtc.AddDays(-30))).Value;
            context.Habits.Add(habit);
            return habit;
        }

        var live = CreateHabit();
        live.Log(dateFrom, advanceDueDate: false);
        var atBoundary = CreateHabit();
        atBoundary.Log(dateFrom, advanceDueDate: false);
        atBoundary.SoftDelete(boundaryUtc);
        var during = CreateHabit();
        during.Log(dateFrom.AddDays(1), advanceDueDate: false);
        during.SoftDelete(boundaryUtc.AddDays(2));
        var after = CreateHabit();
        after.SoftDelete(boundaryUtc.AddYears(1));
        var legacy = CreateHabit();
        legacy.SoftDelete(boundaryUtc);
        typeof(Habit).GetProperty(nameof(Habit.DeletedAtUtc))!.SetValue(legacy, null);
        var earlyTask = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, user.Id, "Task",
            null, null, DueDate: dateFrom.AddDays(1),
            CreatedAtUtc: boundaryUtc.AddDays(-30))).Value;
        context.Habits.Add(earlyTask);
        earlyTask.Log(dateFrom.AddDays(1), advanceDueDate: false);
        earlyTask.SoftDelete(boundaryUtc.AddDays(-1));
        var included = new[] { live, atBoundary, during, after, legacy, earlyTask };
        var all = included.ToList();
        for (var index = 0; index < 250; index++)
        {
            var old = CreateHabit();
            old.SoftDelete(boundaryUtc.AddTicks(-1 - index));
            all.Add(old);
        }
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var mediator = Substitute.For<IMediator>();
        mediator.Send(Arg.Any<GetOrCreateReferralCodeCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success("ABCD2345"));
        var streaks = Substitute.For<IUserStreakService>();
        streaks.RecalculateAsync(user.Id, false, Arg.Any<CancellationToken>())
            .Returns(new UserStreakState(3, 8, dateTo));
        var unitOfWork = Substitute.For<IUnitOfWork>();
        unitOfWork.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result<RecapResponse>>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result<RecapResponse>>>>(0)(
                call.ArgAt<CancellationToken>(1)));
        var recapStore = Substitute.For<IClosedMonthRecapStore>();
        recapStore.FindResponseJsonAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<DateOnly>(),
                Arg.Any<CancellationToken>())
            .Returns((string?)null);
        var handler = new GetRecapQueryHandler(new GenericRepository<Habit>(context),
            new GenericRepository<Goal>(context), new GenericRepository<User>(context), streaks,
            Options.Create(new FrontendSettings { BaseUrl = "https://app.useorbit.org" }), mediator,
            recapStore, unitOfWork);
        var request = new GetRecapQuery(user.Id, dateFrom, dateTo, period,
            ClosedYear: period == "week" ? null : dateFrom.Year,
            ClosedMonth: period == "month" ? dateFrom.Month : null,
            ClosedWeekStart: period == "week" ? dateFrom : null);

        counter.Reset();
        var result = await handler.Handle(request, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Metrics.Should().BeEquivalentTo(WorkedMetrics(period, live, atBoundary, during, after, legacy));
        var habitRead = counter.Commands.Single(command => command.Sql.Contains("FROM \"Habits\"", StringComparison.Ordinal)
            && !command.Sql.Contains("JOIN", StringComparison.Ordinal));
        habitRead.Rows.Should().Be(included.Length);
    }

    private static RetrospectiveMetrics WorkedMetrics(string period, Habit live, Habit atBoundary, Habit during, Habit after, Habit legacy)
    {
        var (completionRate, scheduled, periodDays, consistency, liveRate, liveScheduled) = period switch
        {
            "month" => (3, 94, 30, new[] { 12, 6, 0, 0, 0, 0, 0 }, 3, 30),
            "week" => (12, 25, 7, new[] { 40, 25, 0, 0, 0, 0, 0 }, 14, 7),
            _ => (0, 1099, 365, new[] { 0, 0, 0, 1, 1, 0, 0 }, 0, 365)
        };
        var dayPoints = new List<CompletionSeriesPoint>
        {
            new(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 1), 5, 2, 40),
            new(new DateOnly(2026, 6, 2), new DateOnly(2026, 6, 2), 4, 1, 25),
            new(new DateOnly(2026, 6, 3), new DateOnly(2026, 6, 3), 4, 0, 0)
        };
        var series = period switch
        {
            "year" => new CompletionSeries("week", [
                new(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 4), 16, 3, 19),
                .. Enumerable.Range(0, 51).Select(week => new CompletionSeriesPoint(
                    new DateOnly(2026, 1, 5).AddDays(7 * week), new DateOnly(2026, 1, 11).AddDays(7 * week), 21, 0, 0)),
                new(new DateOnly(2026, 12, 28), new DateOnly(2026, 12, 31), 12, 0, 0)]),
            _ => new CompletionSeries("day", [
                .. dayPoints,
                .. Enumerable.Range(4, period == "week" ? 4 : 27).Select(day => new CompletionSeriesPoint(
                    new DateOnly(2026, 6, day), new DateOnly(2026, 6, day), 3, 0, 0))])
        };
        var liveCompleted = 1;
        return new RetrospectiveMetrics(completionRate, 4, scheduled, 2, periodDays, 3, 8, 0, consistency,
            [
                new("Habit", null, 100, 1, 1, false, atBoundary.Id),
                new("Habit", null, 33, 1, 3, false, during.Id),
                new("Habit", null, liveRate, liveCompleted, liveScheduled, false, live.Id)
            ],
            [
                new("Habit", null, 0, 0, liveScheduled, false, after.Id),
                new("Habit", null, 0, 0, liveScheduled, false, legacy.Id),
                new("Habit", null, liveRate, liveCompleted, liveScheduled, false, live.Id)
            ], series);
    }
}
