using System.Globalization;
using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Orbit.Api.Mcp;
using Orbit.Api.Mcp.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Mcp;

public partial class McpWritePersistenceTests
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("ar-SA")]
    public async Task GetHabitMetrics_PrintsTheRateOfTheCalculatorInEachCulture(string culture)
    {
        using var database = new SqliteOrbitDbContextFactory();
        var db = database.Context;
        var user = User.Create("MCP", "mcp@example.com").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read", FrequencyUnit.Day, 1, Today.AddDays(-60))).Value;
        foreach (var daysAgo in (int[])[1, 2, 3, 10, 11, 12, 13, 14])
            habit.Log(Today.AddDays(-daysAgo), advanceDueDate: false).IsSuccess.Should().BeTrue();
        db.AddRange(user, habit);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var services = Services(db);
        var tools = new HabitTools(services.GetRequiredService<IMediator>(), services.GetRequiredService<IUserDateService>(),
            new McpExecutorBridge(Executor(db, services)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"));
        var previous = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var text = (await tools.GetHabitMetrics(principal, habit.Id.ToString())).AsText();

            text.Should().Contain("Total Completions: 8\n");
            text.Should().Contain("Weekly Completion Rate: 43%\n");
            text.Should().Contain("Monthly Completion Rate: 27%\n");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task GetHabitMetrics_OfAHabitWithNoLog_SaysNeverCompleted()
    {
        using var database = new SqliteOrbitDbContextFactory();
        var db = database.Context;
        var user = User.Create("MCP", "mcp@example.com").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read", FrequencyUnit.Day, 1, Today.AddDays(-60))).Value;
        db.AddRange(user, habit);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var services = Services(db);
        var tools = new HabitTools(services.GetRequiredService<IMediator>(), services.GetRequiredService<IUserDateService>(),
            new McpExecutorBridge(Executor(db, services)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"));

        var text = (await tools.GetHabitMetrics(principal, habit.Id.ToString())).AsText();

        text.Should().Contain("Weekly Completion Rate: 0%\n").And.EndWith("Never completed");
    }
}
