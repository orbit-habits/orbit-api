using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Orbit.Application.Chat;
using Orbit.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace Orbit.Infrastructure.Tests.Persistence;

public class ChatContextScaleTests(ITestOutputHelper output)
{
    [Fact]
    public void Candidates_TranslateNarrowProjectionForPostgres()
    {
        using var db = new OrbitDbContext(new DbContextOptionsBuilder<OrbitDbContext>()
            .UseNpgsql("Host=unused;Database=translation_only").Options);
        var userId = Guid.NewGuid();

        var sql = ChatHabitCandidate.Select(db.Habits.AsNoTracking().Where(habit => habit.UserId == userId),
            new DateOnly(2026, 4, 3)).ToQueryString();

        sql.Should().Contain("EXISTS").And.Contain("\"Title\"").And.Contain("\"UserId\"")
            .And.NotContain("JOIN").And.NotContain("\"Description\"").And.NotContain("\"ReminderTimes\"")
            .And.NotContain("\"Note\"");
        sql.Should().NotContain("h.\"ChecklistItems\"");
        output.WriteLine(sql);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(2000)]
    public Task HistoryTurn_BoundsQueriesAndRows(int habitCount) => new ChatTurnWorkload(output).RunAsync(habitCount);
}
