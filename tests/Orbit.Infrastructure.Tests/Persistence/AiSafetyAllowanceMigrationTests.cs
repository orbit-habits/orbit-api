using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Orbit.Application.Common;
using Orbit.Infrastructure.Migrations;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class AiSafetyAllowanceMigrationTests
{
    [Fact]
    public void Migrations_UpdateExistingRowsAndMatchRuntimeFallbacks()
    {
        UpdatedValues(new FitAiSafetyBudgetsToAllowances().UpOperations).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [AppConfigKeys.FreeAiCallsPerDay] = AppConfigKeys.DefaultFreeAiCallsPerDay.ToString(),
            [AppConfigKeys.FreeAiMicroDollarsPerDay] = "150000",
            [AppConfigKeys.ProAiCallsPerWeek] = "5500",
            [AppConfigKeys.ProAiMicroDollarsPerWeek] = "6000000"
        });
        UpdatedValues(new FitAiLimitsToTheSubscription().UpOperations).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [AppConfigKeys.ProAiMessagesPerWeek] = AppConstants.DefaultProAiMessages.ToString(),
            [AppConfigKeys.ProAiCallsPerWeek] = AppConfigKeys.DefaultProAiCallsPerWeek.ToString(),
            [AppConfigKeys.FreeAiMicroDollarsPerDay] = AppConfigKeys.DefaultFreeAiMicroDollarsPerDay.ToString(),
            [AppConfigKeys.ProAiMicroDollarsPerWeek] = AppConfigKeys.DefaultProAiMicroDollarsPerWeek.ToString()
        });
        using var context = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=unused").Options);
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public void Rollback_RestoresPreviousSafetyCaps()
    {
        var migration = new FitAiSafetyBudgetsToAllowances();
        UpdatedValues(migration.DownOperations).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [AppConfigKeys.FreeAiCallsPerDay] = "45",
            [AppConfigKeys.FreeAiMicroDollarsPerDay] = "20000",
            [AppConfigKeys.ProAiCallsPerWeek] = "2250",
            [AppConfigKeys.ProAiMicroDollarsPerWeek] = "1750000"
        });
        UpdatedValues(new FitAiLimitsToTheSubscription().DownOperations).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [AppConfigKeys.ProAiMessagesPerWeek] = "250",
            [AppConfigKeys.ProAiCallsPerWeek] = "5500",
            [AppConfigKeys.FreeAiMicroDollarsPerDay] = "150000",
            [AppConfigKeys.ProAiMicroDollarsPerWeek] = "6000000"
        });
    }

    private static Dictionary<string, string> UpdatedValues(IReadOnlyList<MigrationOperation> operations)
    {
        operations.Should().OnlyContain(operation => operation is UpdateDataOperation
            || operation is SqlOperation && ((SqlOperation)operation).Sql.StartsWith("SET LOCAL lock_timeout", StringComparison.Ordinal));
        return operations.OfType<UpdateDataOperation>().Select(update =>
        {
            update.Table.Should().Be("AppConfigs");
            update.KeyColumns.Should().Equal("Key");
            update.Columns.Should().Equal("Value");
            return new KeyValuePair<string, string>(update.KeyValues[0, 0].Should().BeOfType<string>().Subject,
                update.Values[0, 0].Should().BeOfType<string>().Subject);
        }).ToDictionary();
    }
}
