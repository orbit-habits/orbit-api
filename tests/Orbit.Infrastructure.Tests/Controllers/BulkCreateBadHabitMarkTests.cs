using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Orbit.Domain.Entities;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Controllers;

/// <summary>A sub-habit sent with no bad-habit mark takes the one of the parent made with it. A sent mark always wins.</summary>
public class BulkCreateBadHabitMarkTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Theory]
    [InlineData("true", "Vape", "", true)]
    [InlineData("true", "Vape", ""","isBadHabit":null""", true)]
    [InlineData("true", "Vape", ""","isBadHabit":false""", false)]
    [InlineData("true", "No vape", "", false)]
    [InlineData("false", "Vape", "", false)]
    [InlineData("false", "Vape", ""","isBadHabit":true""", true)]
    public async Task SubHabit_TakesTheMarkOfTheParentOnlyWhenItSendsNone(string parentMark, string childTitle, string childMark, bool expected)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("User", "bulk-mark@example.test").Value;
        user.GrantLifetimePro();
        factory.Context.Users.Add(user);
        await factory.Context.SaveChangesAsync();
        await using var host = new BulkHabitsPipelineHost(factory.CreateContext, new(), Today);

        var response = await host.SendAsync(user.Id, "", $$"""
            {"habits":[{"title":"Smoke","frequencyUnit":"Day","frequencyQuantity":1,"isBadHabit":{{parentMark}},
              "subHabits":[{"title":"{{childTitle}}"{{childMark}}}]}]}
            """, "bulk-mark");

        response.Response.StatusCode.Should().Be(201);
        await using var saved = factory.CreateContext();
        (await saved.Habits.SingleAsync(habit => habit.ParentHabitId != null)).IsBadHabit.Should().Be(expected);
    }
}
