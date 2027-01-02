using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Orbit.Api.Controllers;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Persistence;

public sealed class RemoveOrbitGuidedFlowsFlagMigrationTests
{
    private const string Flag = "orbit_guided_flows";
    private const string MigrationId = "20261227020042_RemoveOrbitGuidedFlowsFlag";
    private const string OtherFlag = "gamification_free_tier";

    [Fact]
    public void Model_SeedsNoGuidedFlowsFlagAndMatchesSnapshot()
    {
        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var model = context.GetService<IDesignTimeModel>().Model;

        model.FindEntityType(typeof(AppFeatureFlag))!.GetSeedData()
            .Select(flag => flag[nameof(AppFeatureFlag.Key)]).Should().NotContain(Flag);
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void Up_DeletesTheFlagRowUnderALockTimeoutAndPassesTheMigrationGates()
    {
        var migration = new RemoveOrbitGuidedFlowsFlag();
        var operations = migration.UpOperations;
        var policy = new MigrationLockPolicy("20261101210800_PersistServerConversations", "applied in production before this gate", []);

        operations.Should().HaveCount(2);
        operations[0].Should().BeOfType<SqlOperation>().Which.Sql.Should().Contain("lock_timeout");
        var deletion = operations[1].Should().BeOfType<DeleteDataOperation>().Subject;
        deletion.Table.Should().Be("AppFeatureFlags");
        deletion.KeyColumns.Should().Equal("Key");
        deletion.KeyValues[0, 0].Should().Be(Flag);
        RollingMigrationGate.Check(nameof(RemoveOrbitGuidedFlowsFlag), operations).Should().BeEmpty();
        MigrationLockGate.Check(MigrationId, operations, policy).Should().BeEmpty();
        MigrationLockGate.Check(MigrationId, migration.DownOperations, policy).Should().BeEmpty();
    }

    [Fact]
    public async Task Up_WithAccountRows_RemovesTheFlagAndItsAccountRowsAndKeepsEveryOtherRow()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var accountA = User.Create("Account A", "guided-a@example.com").Value;
        var accountB = User.Create("Account B", "guided-b@example.com").Value;
        context.Users.AddRange(accountA, accountB);
        context.AppFeatureFlags.Add(AppFeatureFlag.Create(Flag, true, null, "Roll out the guided create, edit and onboarding flows"));
        context.AppFeatureFlagAccounts.AddRange(
            AppFeatureFlagAccount.Create(Flag, accountA.Id),
            AppFeatureFlagAccount.Create(OtherFlag, accountB.Id));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var retainedFlags = await RetainedFlagsAsync(context);
        retainedFlags.Should().Contain(flag => flag.Key == OtherFlag);

        await RunAsync(context, new RemoveOrbitGuidedFlowsFlag().UpOperations);

        (await context.AppFeatureFlags.AsNoTracking().ToArrayAsync()).Should().BeEquivalentTo(retainedFlags);
        var target = (await context.AppFeatureFlagAccounts.AsNoTracking().ToArrayAsync()).Should().ContainSingle().Subject;
        target.FlagKey.Should().Be(OtherFlag);
        target.UserId.Should().Be(accountB.Id);
        (await context.Users.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Up_WithOnlyTheFlagRow_RemovesIt()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        context.AppFeatureFlags.Add(AppFeatureFlag.Create(Flag, true, null, "Roll out the guided create, edit and onboarding flows"));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var retainedFlags = await RetainedFlagsAsync(context);

        await RunAsync(context, new RemoveOrbitGuidedFlowsFlag().UpOperations);

        (await context.AppFeatureFlags.AsNoTracking().ToArrayAsync()).Should().BeEquivalentTo(retainedFlags);
    }

    [Fact]
    public async Task Up_WithNoFlagRow_SucceedsAndChangesNothing()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var account = User.Create("Account", "guided-none@example.com").Value;
        context.Users.Add(account);
        context.AppFeatureFlagAccounts.Add(AppFeatureFlagAccount.Create(OtherFlag, account.Id));
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var flags = await context.AppFeatureFlags.AsNoTracking().ToArrayAsync();
        flags.Should().NotContain(flag => flag.Key == Flag);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await RunAsync(context, new RemoveOrbitGuidedFlowsFlag().UpOperations);

            (await context.AppFeatureFlags.AsNoTracking().ToArrayAsync()).Should().BeEquivalentTo(flags);
            (await context.AppFeatureFlagAccounts.AsNoTracking().ToArrayAsync()).Should().ContainSingle()
                .Which.FlagKey.Should().Be(OtherFlag);
        }
    }

    [Fact]
    public async Task Down_RestoresTheSeededFlagRowAndKeepsEveryOtherRow()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var flags = await context.AppFeatureFlags.AsNoTracking().ToArrayAsync();

        await RunAsync(context, new RemoveOrbitGuidedFlowsFlag().DownOperations);

        var restored = await context.AppFeatureFlags.AsNoTracking().SingleAsync(flag => flag.Key == Flag);
        restored.Enabled.Should().BeTrue();
        restored.PlanRequirement.Should().BeNull();
        restored.Description.Should().Be("Roll out the guided create, edit and onboarding flows");
        restored.UpdatedAtUtc.Should().Be(new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc));
        (await RetainedFlagsAsync(context)).Should().BeEquivalentTo(flags);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeededModel_GetConfig_StillServesOrbitGuidedFlowsOnForEveryAccountWithNoRow(bool pro)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var account = User.Create("Account", $"guided-config-{pro}@example.com").Value;
        account.StartTrial(DateTime.UtcNow.AddDays(-1));
        if (pro)
            account.GrantLifetimePro();
        context.Users.Add(account);
        await context.SaveChangesAsync();
        (await context.AppFeatureFlags.AnyAsync(flag => flag.Key == Flag)).Should().BeFalse();

        var features = await ReadFeaturesFromGetConfigAsync(context, account.Id);

        features.GetProperty(Flag).GetProperty("enabled").GetBoolean().Should().BeTrue();
        features.GetProperty(Flag).GetProperty("planRequirement").ValueKind.Should().Be(JsonValueKind.Null);
        features.EnumerateObject().Select(feature => feature.Name).Should().Contain(["phrase_reader_ai_disabled", OtherFlag])
            .And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task GetConfig_AfterDown_ServesTheRestoredRowOnce()
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var context = factory.Context;
        var account = User.Create("Account", "guided-down@example.com").Value;
        context.Users.Add(account);
        await context.SaveChangesAsync();
        await RunAsync(context, new RemoveOrbitGuidedFlowsFlag().DownOperations);
        await context.Database.ExecuteSqlRawAsync("""UPDATE "AppFeatureFlags" SET "PlanRequirement" = 'Pro' WHERE "Key" = 'orbit_guided_flows';""");

        var features = await ReadFeaturesFromGetConfigAsync(context, account.Id);

        features.EnumerateObject().Count(feature => feature.Name == Flag).Should().Be(1);
        features.GetProperty(Flag).GetProperty("planRequirement").GetString().Should().Be("Pro");
    }

    [PostgresFact]
    public Task PostgresMigrate_RemovesOnlyTheGuidedFlowsRowsAndDownRestoresTheFlag() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var account = User.Create("Guided", "guided-postgres@example.com").Value;
        await using var previous = PostgresTestDatabase.OpenAiRenameUserContext(db);
        previous.Users.Add(account);
        previous.AppFeatureFlagAccounts.AddRange(
            AppFeatureFlagAccount.Create(Flag, account.Id),
            AppFeatureFlagAccount.Create(OtherFlag, account.Id));
        await previous.SaveChangesAsync();
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(MigrationId);

        (await CountFlagRowsAsync(db, Flag)).Should().Be(0);
        (await db.AppFeatureFlagAccounts.AsNoTracking().Select(target => target.FlagKey).ToArrayAsync())
            .Should().Equal(OtherFlag);
        (await CountFlagRowsAsync(db, OtherFlag)).Should().Be(1);
        (await ReadFeaturesFromGetConfigAsync(previous, account.Id)).GetProperty(Flag).GetProperty("enabled").GetBoolean().Should().BeTrue();

        await migrator.MigrateAsync("20261227004146_RemoveAiChangePlanFlag");

        (await db.AppFeatureFlags.AsNoTracking().SingleAsync(flag => flag.Key == Flag)).Enabled.Should().BeTrue();
    }, "20261227004146_RemoveAiChangePlanFlag");

    private static Task<AppFeatureFlag[]> RetainedFlagsAsync(OrbitDbContext context) =>
        context.AppFeatureFlags.AsNoTracking().Where(flag => flag.Key != Flag).ToArrayAsync();

    private static Task<int> CountFlagRowsAsync(OrbitDbContext context, string key) =>
        context.Database.SqlQuery<int>($"""
            SELECT COUNT(*)::int AS "Value" FROM "AppFeatureFlags" WHERE "Key" = {key}
            """).SingleAsync();

    private static async Task RunAsync(OrbitDbContext context, IReadOnlyList<MigrationOperation> operations)
    {
        var model = context.GetService<IDesignTimeModel>().Model;
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var withoutLockTimeout = operations
            .Where(operation => operation is not SqlOperation { Sql: var sql } || !sql.Contains("lock_timeout"))
            .ToArray();
        foreach (var command in generator.Generate(withoutLockTimeout, model))
            await context.Database.ExecuteSqlRawAsync(command.CommandText);
        context.ChangeTracker.Clear();
    }

    private static async Task<JsonElement> ReadFeaturesFromGetConfigAsync(OrbitDbContext context, Guid userId)
    {
        var configService = Substitute.For<IAppConfigService>();
        configService.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, string>());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var featureFlags = new FeatureFlagService(
            context,
            cache,
            Substitute.For<IHostEnvironment>(),
            new ConfigurationBuilder().Build());
        var controller = new ConfigController(configService, featureFlags, Substitute.For<ILogger<ConfigController>>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"))
                }
            }
        };

        var result = (OkObjectResult)await controller.GetConfig(CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(result.Value, JsonSerializerOptions.Web);
        return payload.GetProperty("features").Clone();
    }
}
