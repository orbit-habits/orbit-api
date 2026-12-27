using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class RemoveAiChangePlanFlagMigrationTests
{
    private const string Flag = "ai_change_plan";

    [Fact]
    public void Model_SeedsNoChangePlanFlagAndMatchesSnapshot()
    {
        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var model = context.GetService<IDesignTimeModel>().Model;

        model.FindEntityType(typeof(AppFeatureFlag))!.GetSeedData()
            .Select(flag => flag[nameof(AppFeatureFlag.Key)]).Should().NotContain(Flag);
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void Up_DeletesTheFlagRowUnderALockTimeoutWithoutSchemaContraction()
    {
        var operations = new RemoveAiChangePlanFlag().UpOperations;

        operations.Should().HaveCount(2);
        operations[0].Should().BeOfType<SqlOperation>().Which.Sql.Should().Contain("lock_timeout");
        var deletion = operations[1].Should().BeOfType<DeleteDataOperation>().Subject;
        deletion.Table.Should().Be("AppFeatureFlags");
        deletion.KeyColumns.Should().Equal("Key");
        deletion.KeyValues[0, 0].Should().Be(Flag);
        RollingMigrationGate.Check(nameof(RemoveAiChangePlanFlag), operations).Should().BeEmpty();
        MigrationLockGate.Check("20261227004146_RemoveAiChangePlanFlag", operations,
            new MigrationLockPolicy("20261101210800_PersistServerConversations", "applied in production before this gate", [])).Should().BeEmpty();
    }

    [Fact]
    public async Task Migration_RemovesOnlyTheChangePlanFlagAndCascadesToItsTargetsAndRestoresTheOriginalSeed()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var accountA = User.Create("Account A", "migration-a@example.com").Value;
        var accountB = User.Create("Account B", "migration-b@example.com").Value;
        context.Users.AddRange(accountA, accountB);
        context.AppFeatureFlags.Add(AppFeatureFlag.Create(Flag, true, null, "Turned on for every account"));
        context.AppFeatureFlagAccounts.AddRange(
            AppFeatureFlagAccount.Create(Flag, accountA.Id),
            AppFeatureFlagAccount.Create(Flag, accountB.Id),
            AppFeatureFlagAccount.Create("ai_eval_trace", accountA.Id));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var retainedFlags = await context.AppFeatureFlags.AsNoTracking()
            .Where(flag => flag.Key != Flag).ToArrayAsync();
        retainedFlags.Should().NotBeEmpty();
        var migration = new RemoveAiChangePlanFlag { ActiveProvider = "Microsoft.EntityFrameworkCore.Sqlite" };
        var model = context.GetService<IDesignTimeModel>().Model;
        var generator = context.GetService<IMigrationsSqlGenerator>();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            foreach (var command in generator.Generate(WithoutLockTimeout(migration.UpOperations), model))
                await context.Database.ExecuteSqlRawAsync(command.CommandText);

            (await context.AppFeatureFlags.AsNoTracking().ToArrayAsync()).Should().BeEquivalentTo(retainedFlags);
            var target = (await context.AppFeatureFlagAccounts.AsNoTracking().ToArrayAsync())
                .Should().ContainSingle().Subject;
            target.FlagKey.Should().Be("ai_eval_trace");
            target.UserId.Should().Be(accountA.Id);
            (await context.Users.CountAsync()).Should().Be(2);
        }

        foreach (var command in generator.Generate(WithoutLockTimeout(migration.DownOperations), model))
            await context.Database.ExecuteSqlRawAsync(command.CommandText);

        var restored = await context.AppFeatureFlags.AsNoTracking().SingleAsync(flag => flag.Key == Flag);
        restored.Enabled.Should().BeFalse();
        restored.PlanRequirement.Should().BeNull();
        restored.Description.Should().Be("The model is the only owner of the act-or-ask decision on the short-prompt chat path");
        restored.UpdatedAtUtc.Should().Be(new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc));
        (await context.AppFeatureFlags.AsNoTracking().Where(flag => flag.Key != Flag).ToArrayAsync())
            .Should().BeEquivalentTo(retainedFlags);
    }

    private static IReadOnlyList<MigrationOperation> WithoutLockTimeout(IReadOnlyList<MigrationOperation> operations) =>
        operations.Where(operation => operation is not SqlOperation { Sql: var sql } || !sql.Contains("lock_timeout")).ToArray();
}
