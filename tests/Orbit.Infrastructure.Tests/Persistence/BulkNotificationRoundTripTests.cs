using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Notifications.Commands;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BulkNotificationRoundTripTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkCommand_EightyIds_UseTheSameSelectCountAsTenAndSaveOnce(bool delete)
    {
        var small = await RunAsync(delete, 10);
        var large = await RunAsync(delete, 80);

        large.Selects.Should().Be(small.Selects);
        large.Saves.Should().Be(1);
        small.Saves.Should().Be(1);
        large.Applied.Should().Be(80);
        large.Persisted.Should().Be(80);
    }

    [Fact]
    public async Task BulkDelete_IdOfAnotherAccountAndUnknownId_AreFailedItemsAndNothingElseChanges()
    {
        var saves = new SaveCounter();
        using var factory = new SqliteOrbitDbContextFactory(saves);
        var context = factory.Context;
        var owner = Guid.NewGuid();
        var own = Notification.Create(owner, "Own", "Body");
        var foreign = Notification.Create(Guid.NewGuid(), "Foreign", "Body");
        context.Notifications.AddRange(own, foreign);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        saves.Count = 0;
        var unknown = Guid.NewGuid();

        var result = await new BulkDeleteNotificationsCommandHandler(
                new GenericRepository<Notification>(context), new UnitOfWork(context, new DatabaseConnectionSettings()))
            .Handle(new BulkDeleteNotificationsCommand(owner, [own.Id, foreign.Id, unknown]), CancellationToken.None);

        result.Value.Results.Select(r => r.Status).Should()
            .Equal(BulkItemStatus.Success, BulkItemStatus.Failed, BulkItemStatus.Failed);
        saves.Count.Should().Be(1);
        var rows = await context.Notifications.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        rows.Single(r => r.Id == own.Id).IsDeleted.Should().BeTrue();
        rows.Single(r => r.Id == foreign.Id).IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task BulkMarkRead_OnlyForeignIds_SavesNothing()
    {
        var saves = new SaveCounter();
        using var factory = new SqliteOrbitDbContextFactory(saves);
        var context = factory.Context;
        var foreign = Notification.Create(Guid.NewGuid(), "Foreign", "Body");
        context.Notifications.Add(foreign);
        await context.SaveChangesAsync();
        saves.Count = 0;

        var result = await new BulkMarkNotificationsReadCommandHandler(
                new GenericRepository<Notification>(context), new UnitOfWork(context, new DatabaseConnectionSettings()))
            .Handle(new BulkMarkNotificationsReadCommand(Guid.NewGuid(), [foreign.Id]), CancellationToken.None);

        result.Value.Results.Should().ContainSingle().Which.Status.Should().Be(BulkItemStatus.Failed);
        saves.Count.Should().Be(0);
        (await context.Notifications.AsNoTracking().SingleAsync()).IsRead.Should().BeFalse();
    }

    private static async Task<(int Selects, int Saves, int Applied, int Persisted)> RunAsync(bool delete, int count)
    {
        var commands = new CountingDbCommandInterceptor();
        var saves = new SaveCounter();
        using var factory = new SqliteOrbitDbContextFactory(commands, saves);
        var context = factory.Context;
        var owner = Guid.NewGuid();
        var rows = Enumerable.Range(0, count).Select(i => Notification.Create(owner, $"N{i}", "Body")).ToList();
        context.Notifications.AddRange(rows);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        commands.Reset();
        saves.Count = 0;
        var repository = new GenericRepository<Notification>(context);
        var work = new UnitOfWork(context, new DatabaseConnectionSettings());
        var ids = rows.Select(r => r.Id).ToList();

        var result = delete
            ? await new BulkDeleteNotificationsCommandHandler(repository, work)
                .Handle(new BulkDeleteNotificationsCommand(owner, ids), CancellationToken.None)
            : await new BulkMarkNotificationsReadCommandHandler(repository, work)
                .Handle(new BulkMarkNotificationsReadCommand(owner, ids), CancellationToken.None);

        var persisted = await context.Notifications.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(n => delete ? n.IsDeleted : n.IsRead);
        return (commands.SelectCommandCount, saves.Count,
            result.Value.Results.Count(r => r.Status == BulkItemStatus.Success), persisted);
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
