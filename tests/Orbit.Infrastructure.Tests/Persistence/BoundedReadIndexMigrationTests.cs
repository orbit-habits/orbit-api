using FluentAssertions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Migrations;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class BoundedReadIndexMigrationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void LatestMigrationTarget_IncludesBothMergedModelsAndMatchesSnapshot()
    {
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        migrations.Migrations.Keys.Where(id => id.EndsWith("_AddBoundedReadState", StringComparison.Ordinal)
            || id.EndsWith("_PersistOAuthClients", StringComparison.Ordinal)
            || id.EndsWith("_CompleteBoundedReadIndexes", StringComparison.Ordinal)).Should().Equal(
            "20261102113348_AddBoundedReadState",
            "20261102153013_PersistOAuthClients",
            "20261102193912_CompleteBoundedReadIndexes");
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var latestType = migrations.Migrations.OrderBy(entry => entry.Key, StringComparer.Ordinal).Last().Value;
        var target = initializer.Initialize(
            migrations.CreateMigration(latestType, db.Database.ProviderName!).TargetModel, designTime: true);
        var snapshot = initializer.Initialize(new OrbitDbContextModelSnapshot().Model, designTime: true);

        target.FindEntityType("Orbit.Domain.Entities.OAuthClient").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.XpDailyTotal").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.EmailChallenge").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.MarketingDelivery").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.MarketingBroadcastDelivery").Should().BeNull();
        target.FindEntityType("Orbit.Domain.Entities.User")!.FindProperty("GoogleAccessTokenExpiresAtUtc").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.Habit")!.FindProperty("LongestRecordedStreak").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.Habit")!.FindProperty("MonthDays").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.PendingAgentOperationState")!.FindProperty("ExecutionJson").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.PendingAgentOperationState")!.FindProperty("RevisedPreviewJson").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.PendingAgentOperationState")!.FindProperty("PreviewRevised")!.IsNullable
            .Should().BeTrue("an operation stored before the flag existed has unknown revisions");
        target.FindEntityType("Orbit.Domain.Entities.User")!.FindProperty("MascotMotionEnabled").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.User")!.FindProperty("PhraseReadsToday").Should().NotBeNull();
        target.FindEntityType("Orbit.Domain.Entities.PendingClarification")!.FindProperty("ClientContextJson")!.IsNullable
            .Should().BeTrue("a clarification stashed before the column existed has no stored client context");
        target.FindEntityType("Orbit.Domain.Entities.User")!.FindProperty("FirstHabitNudgeSentAtUtc")!.IsNullable
            .Should().BeTrue("an account created before the column existed has no recorded nudge time");
        target.FindEntityType("Orbit.Domain.Entities.User")!.GetProperties().Select(property => property.GetColumnName())
            .Should().Contain(["HasTriedAi", "ProactiveAiEnabled"])
            .And.NotContain(["HasTriedAstra", "ProactiveAstraEnabled"]);
        target.FindEntityType("Orbit.Domain.Entities.AppFeatureFlag")!.GetSeedData()
            .Select(flag => flag["Key"]).Should().NotContain(["ai_change_plan", "orbit_guided_flows"]);
        migrations.Migrations.Keys.Where(id => id.EndsWith("_UnmapLegacyAiNames", StringComparison.Ordinal)
            || id.EndsWith("_RemoveOrbitGuidedFlowsFlag", StringComparison.Ordinal)
            || id.EndsWith("_ReconcileUnmapLegacyAiNamesModel", StringComparison.Ordinal)).Should().Equal(
            "20261227011638_UnmapLegacyAiNames",
            "20261227020042_RemoveOrbitGuidedFlowsFlag",
            migrations.Migrations.Keys.Single(id => id.EndsWith("_ReconcileUnmapLegacyAiNamesModel", StringComparison.Ordinal)));
        var reconciled = migrations.CreateMigration(
            migrations.Migrations.Single(entry => entry.Key.EndsWith("_ReconcileUnmapLegacyAiNamesModel", StringComparison.Ordinal)).Value,
            db.Database.ProviderName!);
        reconciled.UpOperations.Should().BeEmpty();
        reconciled.DownOperations.Should().BeEmpty();
        db.GetService<IMigrationsModelDiffer>().GetDifferences(target.GetRelationalModel(), snapshot.GetRelationalModel())
            .Should().BeEmpty();
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Theory]
    [InlineData(typeof(RestoreBoundedReadIndexes), "20261102072150_RestoreBoundedReadIndexes")]
    [InlineData(typeof(AddBoundedReadState), "20261102113348_AddBoundedReadState")]
    [InlineData(typeof(CompleteBoundedReadIndexes), "20261102193912_CompleteBoundedReadIndexes")]
    public void UnappliedMigrations_MeetLockRulesWithoutExceptions(Type type, string id)
    {
        var migration = (Migration)(Activator.CreateInstance(type) ?? throw new InvalidOperationException());
        migration.ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL";
        var policy = new MigrationLockPolicy("20261101210800_PersistServerConversations", "applied in production before this gate", []);
        MigrationLockGate.Check(id, migration.UpOperations, policy).Should().BeEmpty();
    }

    [Fact]
    public void Migration_AddsReminderAndUserIndexesWithoutChangingTheUsageUniqueKey()
    {
        var migration = new RestoreBoundedReadIndexes();
        var reminderMigration = new RestoreReminderSchedulerIndexes();
        migration.UpOperations.Should().HaveCount(2).And.OnlyContain(operation => operation is SqlOperation || operation is CreateIndexOperation);
        var indexes = migration.UpOperations.Concat(reminderMigration.UpOperations).OfType<CreateIndexOperation>().ToDictionary(index => index.Name);
        indexes["IX_Habits_Reminder"].Columns.Should().Equal("ReminderEnabled", "IsCompleted", "Schedule");
        indexes["IX_Habits_Reminder"].Filter.Should().Be("\"ReminderEnabled\" = TRUE AND \"IsCompleted\" = FALSE");
        migration.UpOperations.OfType<SqlOperation>().Should().OnlyContain(sql => sql.SuppressTransaction);
        indexes["IX_AiUsageDaily_UserId"].Columns.Should().Equal("UserId");
        indexes.Values.Should().OnlyContain(index => !index.IsUnique);
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        db.Database.HasPendingModelChanges().Should().BeFalse();
    }
    [Fact]
    public void MergedIndexMigrations_CreateEachNamedIndexOnce()
    {
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var script = db.GetService<IMigrator>().GenerateScript("20261102071352_DropGeneralTaskCompletionBackfill",
            "20261102073314_RestoreReminderSchedulerIndexes");
        script.Split("CREATE INDEX CONCURRENTLY \"IX_AiUsageDaily_UserId\"", StringSplitOptions.None)
            .Should().HaveCount(2);
        script.Split("CREATE INDEX CONCURRENTLY \"IX_Habits_Reminder\"", StringSplitOptions.None)
            .Should().HaveCount(2);
        new RestoreBoundedReadIndexes().DownOperations.OfType<SqlOperation>()
            .Should().NotContain(sql => sql.Sql.Contains("IX_Habits_Reminder", StringComparison.Ordinal));
    }

    [Fact]
    public void SchemaExpansion_IsRecordedAtomicallyBeforeConcurrentIndexWork()
    {
        var migration = new AddBoundedReadState();
        migration.UpOperations.OfType<SqlOperation>().Should().OnlyContain(sql => !sql.SuppressTransaction);
        migration.DownOperations.OfType<SqlOperation>().Should().OnlyContain(sql => !sql.SuppressTransaction);
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var script = db.GetService<IMigrator>().GenerateScript("20261102102120_PersistStripeCustomerErasureRecovery",
            "20261102193912_CompleteBoundedReadIndexes");
        var history = script.IndexOf("VALUES ('20261102113348_AddBoundedReadState'", StringComparison.Ordinal);
        history.Should().BePositive();
        foreach (var index in new CompleteBoundedReadIndexes().UpOperations.OfType<CreateIndexOperation>())
        {
            var build = script.IndexOf($"CREATE INDEX CONCURRENTLY \"{index.Name}\"", StringComparison.Ordinal);
            build.Should().BeGreaterThan(history);
            script[history..build].Should().Contain("COMMIT;");
        }
    }

    [Theory]
    [InlineData(typeof(RestoreBoundedReadIndexes))]
    [InlineData(typeof(CompleteBoundedReadIndexes))]
    public void ConcurrentBuilds_AlwaysDropTheSameIndexBeforeCreatingIt(Type type)
    {
        var migration = (Migration)(Activator.CreateInstance(type) ?? throw new InvalidOperationException());
        var operations = migration.UpOperations;
        for (var position = 0; position < operations.Count; position++)
        {
            if (operations[position] is not CreateIndexOperation index) continue;
            position.Should().BePositive();
            var drop = operations[position - 1].Should().BeOfType<SqlOperation>().Subject;
            drop.SuppressTransaction.Should().BeTrue();
            drop.Sql.Should().Contain($"DROP INDEX CONCURRENTLY IF EXISTS \"{index.Name}\";");
            index["Npgsql:CreatedConcurrently"].Should().Be(true);
        }
    }

    [Fact]
    public void BoundedSchemaAndIndexes_FollowTheMainSchedulerChangesToTheirTables()
    {
        var migrations = new[] { typeof(Orbit.Infrastructure.Migrations.ScheduledJobIndexes), typeof(AddBoundedReadState), typeof(CompleteBoundedReadIndexes) };
        migrations.Select(type => type.GetCustomAttribute<MigrationAttribute>()!.Id)
            .Should().BeInAscendingOrder(StringComparer.Ordinal);
    }

    [PostgresFact]
    public Task ReminderIndex_IsUsableForTheSchedulerPredicate() => PostgresTestDatabase.WithDatabase(async db =>
    {
        var user = Orbit.Domain.Entities.User.Create("Index", "reminder-index@example.test").Value;
        db.Users.Add(user);
        for (var index = 0; index < 1000; index++)
            db.Habits.Add(Orbit.Domain.Entities.Habit.Create(new(Orbit.Domain.Enums.HabitSchedule.Recurring,
                user.Id, "Reminder", Orbit.Domain.Enums.FrequencyUnit.Day, 1, new DateOnly(2026, 6, 1), ReminderEnabled: index == 0)).Value);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"IX_Habits_Reminder\"");
        await db.Database.ExecuteSqlRawAsync("ANALYZE \"Habits\"");
        const string sql = """
            EXPLAIN SELECT "Id", "NextDueDate" FROM "Habits"
            WHERE "ReminderEnabled" AND NOT "IsCompleted" AND "Schedule" = 2 AND "NextDueDate" <= DATE '2026-06-15'
            """;
        var before = string.Join("\n", await db.Database.SqlQueryRaw<string>(sql).ToListAsync());
        before.Should().NotContain("IX_Habits_Reminder");
        await db.Database.ExecuteSqlRawAsync("""
            CREATE INDEX IF NOT EXISTS "IX_Habits_Reminder" ON "Habits" ("ReminderEnabled", "IsCompleted")
            WHERE "ReminderEnabled" AND NOT "IsCompleted"
            """);
        var after = string.Join("\n", await db.Database.SqlQueryRaw<string>(sql).ToListAsync());
        after.Should().Contain("IX_Habits_Reminder");
        output.WriteLine("Before:\n" + before + "\nAfter:\n" + after);
    });

    [Fact]
    public void ReconciledAiAndGuidedFlowsMerge_EmitsNoExtraSchemaSqlAndMeetsGates()
    {
        const string reconcileId = "20261227032233_ReconcileUnmapLegacyAiNamesModel";
        var migration = new ReconcileUnmapLegacyAiNamesModel { ActiveProvider = "Npgsql.EntityFrameworkCore.PostgreSQL" };
        var policy = new MigrationLockPolicy("20261101210800_PersistServerConversations", "applied in production before this gate", []);
        RollingMigrationGate.Check(reconcileId, migration.UpOperations).Should().BeEmpty();
        MigrationLockGate.Check(reconcileId, migration.UpOperations, policy).Should().BeEmpty();
        MigrationLockGate.Check(reconcileId, migration.DownOperations, policy).Should().BeEmpty();

        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var initializer = db.GetService<IModelRuntimeInitializer>();
        var reconciledTarget = initializer.Initialize(
            migrations.CreateMigration(typeof(ReconcileUnmapLegacyAiNamesModel).GetTypeInfo(), db.Database.ProviderName!).TargetModel,
            designTime: true);
        reconciledTarget.FindEntityType("Orbit.Domain.Entities.User")!.GetProperties()
            .Should().NotContain(property => property.IsShadowProperty() && property.Name.Contains("Astra", StringComparison.Ordinal));

        var script = db.GetService<IMigrator>().GenerateScript(
            "20261227004146_RemoveAiChangePlanFlag",
            reconcileId);
        var unmapHistory = script.IndexOf("VALUES ('20261227011638_UnmapLegacyAiNames'", StringComparison.Ordinal);
        var guidedHistory = script.IndexOf("VALUES ('20261227020042_RemoveOrbitGuidedFlowsFlag'", StringComparison.Ordinal);
        var reconcileHistory = script.IndexOf($"VALUES ('{reconcileId}'", StringComparison.Ordinal);
        unmapHistory.Should().BePositive();
        guidedHistory.Should().BeGreaterThan(unmapHistory);
        reconcileHistory.Should().BeGreaterThan(guidedHistory);

        var reconcileTail = script[guidedHistory..reconcileHistory];
        reconcileTail.Should().NotContain("ALTER ").And.NotContain("DROP ").And.NotContain("DELETE ").And.NotContain("UPDATE ");
    }

    [PostgresFact]
    public Task ReconciledAiAndGuidedFlowsMerge_MigratesCleanlyFromBeforeBothBranchesToHead() =>
        PostgresTestDatabase.WithDatabase(async db =>
        {
            var user = Orbit.Domain.Entities.User.Create("Reconcile", "reconcile-merge@example.test").Value;
            await using var previous = PostgresTestDatabase.OpenAiRenameUserContext(db);
            previous.Users.Add(user);
            previous.AppFeatureFlagAccounts.Add(Orbit.Domain.Entities.AppFeatureFlagAccount.Create("orbit_guided_flows", user.Id));
            await previous.SaveChangesAsync();

            await db.GetService<IMigrator>().MigrateAsync();

            (await db.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
            (await db.Database.GetAppliedMigrationsAsync())
                .Should().Contain("20261227032233_ReconcileUnmapLegacyAiNamesModel");
            (await db.AppFeatureFlags.AsNoTracking().AnyAsync(flag => flag.Key == "orbit_guided_flows")).Should().BeFalse();
            (await db.AppFeatureFlagAccounts.AsNoTracking().AnyAsync(target => target.FlagKey == "orbit_guided_flows")).Should().BeFalse();

            var stored = await db.Users.SingleAsync(candidate => candidate.Id == user.Id);
            stored.SetProactiveAiEnabled(false);
            stored.MarkAiUsed();
            await db.SaveChangesAsync();

            var columns = await db.Database.SqlQueryRaw<string>("""
                SELECT concat_ws(',', "ProactiveAiEnabled", "ProactiveAstraEnabled", "HasTriedAi", "HasTriedAstra") AS "Value"
                FROM "Users" WHERE "Id" = {0}
                """, user.Id).SingleAsync();
            columns.Should().Be("f,t,t,f");
        }, "20261227004146_RemoveAiChangePlanFlag");

}
