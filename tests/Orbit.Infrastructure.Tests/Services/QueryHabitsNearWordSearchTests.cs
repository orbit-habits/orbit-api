using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

public class QueryHabitsNearWordSearchTests
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private static async Task<string> SearchAsync(string search, params string[] titles)
    {
        using var factory = new SqliteOrbitDbContextFactory();
        var user = User.Create("Reader", "near-word@example.test").Value;
        factory.Context.Users.Add(user);
        foreach (var title in titles)
            factory.Context.Habits.Add(Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
                user.Id, title, FrequencyUnit.Day, 1, DueDate: Today)).Value);
        await factory.Context.SaveChangesAsync();
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
        var tool = new QueryHabitsTool(new GenericRepository<Habit>(factory.Context), new GenericRepository<User>(factory.Context),
            dates, new HabitScheduleLogReader(factory.Context));
        var arguments = JsonSerializer.Serialize(new { search });
        return (await tool.ExecuteAsync(JsonDocument.Parse(arguments).RootElement, user.Id, default)).EntityName!;
    }

    [Fact]
    public async Task Search_ATypo_FindsTheTitle()
    {
        var read = await SearchAsync("medtar", "Beber água", "Meditar", "Correr");

        read.Should().Contain("Meditar").And.NotContain("Beber água").And.NotContain("Correr");
    }

    [Fact]
    public async Task Search_ExactTitleWord_KeepsTheStrictResultOnly()
    {
        var read = await SearchAsync("água", "Beber água", "Hidratação do rosto");

        read.Should().Contain("Beber água").And.NotContain("Hidratação do rosto");
    }

    [Fact]
    public async Task Search_AWordWithANearMeaning_FindsNothing()
    {
        var read = await SearchAsync("hidratação", "Beber água", "Correr");

        read.Should().Contain("No item has these words in its name").And.NotContain("Beber água");
    }
}
