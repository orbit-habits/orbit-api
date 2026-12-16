using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Orbit.Application.Calendar.Commands;
using Orbit.Application.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkCalendarSuggestionRoundTripTests
{
    [Fact]
    public async Task DismissSuggestions_EightyItemsCostTheSameReadsAsTenAndOneSave()
    {
        var small = await DismissSuggestions(10);
        var large = await DismissSuggestions(80);

        large.Saves.Should().Be(1);
        small.Saves.Should().Be(1);
        large.Selects.Should().Be(small.Selects);
        large.Dismissed.Should().Be(80);
        large.ForeignDismissed.Should().BeFalse();
        large.NotFound.Should().Be(1);
    }

    private static async Task<(int Saves, int Selects, int Dismissed, bool ForeignDismissed, int NotFound)> DismissSuggestions(int count)
    {
        var counter = new CountingDbCommandInterceptor();
        var saves = new SaveCounter();
        using var factory = new SqliteOrbitDbContextFactory(counter, saves);
        var db = factory.Context;
        var user = User.Create("Caller", "caller@example.com").Value;
        user.StartTrial(DateTime.UtcNow.AddDays(7));
        var other = User.Create("Other", "other@example.com").Value;
        db.Users.AddRange(user, other);
        var mine = Enumerable.Range(0, count).Select(i =>
            GoogleCalendarSyncSuggestion.Create(user.Id, $"mine-{i}", $"Mine {i}", DateTime.UtcNow, "{}", DateTime.UtcNow)).ToList();
        var foreign = GoogleCalendarSyncSuggestion.Create(other.Id, "foreign", "Foreign", DateTime.UtcNow, "{}", DateTime.UtcNow);
        db.GoogleCalendarSyncSuggestions.AddRange(mine);
        db.GoogleCalendarSyncSuggestions.Add(foreign);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var payGate = new PayGateService(new GenericRepository<Habit>(db), new GenericRepository<User>(db), Substitute.For<IAppConfigService>(),
            Substitute.For<IUserDateService>(), Substitute.For<IFeatureFlagService>());
        var handler = new DismissCalendarSuggestionsCommandHandler(new GenericRepository<GoogleCalendarSyncSuggestion>(db), payGate,
            new UnitOfWork(db, new DatabaseConnectionSettings()));
        counter.Reset();
        saves.Count = 0;

        var result = await handler.Handle(new(user.Id, [.. mine.Select(s => s.Id), foreign.Id]), default);

        var selects = counter.SelectCommandCount;
        db.ChangeTracker.Clear();
        var stored = await db.GoogleCalendarSyncSuggestions.AsNoTracking().ToListAsync();
        return (saves.Count, selects, stored.Count(s => s.UserId == user.Id && s.DismissedAtUtc != null),
            stored.Single(s => s.UserId == other.Id).DismissedAtUtc != null,
            result.Value.Results.Count(item => item.Status == "not_found"));
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        internal int Count { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
