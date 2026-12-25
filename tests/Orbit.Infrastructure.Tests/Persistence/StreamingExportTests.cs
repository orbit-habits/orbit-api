using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Goals.Services;
using Orbit.Application.Profile.Queries;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

public class StreamingExportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_StreamsTenThousandTurnsInBoundedBatchesAndKeepsTheContent(bool duplicateSortKeys)
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Export", "export-stream@example.test").Value;
        db.Users.Add(user);
        for (var index = 0; index < 150; index++)
        {
            var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Read " + index, FrequencyUnit.Day, 1, new DateOnly(2026, 6, 1))).Value;
            db.Habits.Add(habit);
            for (var day = 0; day < 10; day++)
                db.HabitLogs.Add(habit.Log(new DateOnly(2026, 6, 1).AddDays(day), new string('x', 512)).Value);
        }
        var instant = DateTime.UtcNow;
        for (var index = 0; index < 10_000; index++)
            db.ConversationTurns.Add(ConversationTurn.Create(user.Id, Guid.NewGuid(), "user", instant.AddSeconds(duplicateSortKeys ? 0 : index), null, "Text " + index, "[]").Value);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repos = Repositories(db);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 6, 1));
        var progress = Substitute.For<IGoalProgressReadSyncer>();
        progress.ComputeFreshValuesAsync(user.Id, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, int>());
        var original = await new ExportUserDataQueryHandler(repos, dates, progress).Handle(new(user.Id), default);
        var result = await new StreamUserDataQueryHandler(repos, dates, progress).Handle(new(user.Id), default);
        counter.Reset();
        using var destination = new MemoryStream();
        using var transport = new AsyncOnlyWriteStream(destination);
        await result.Value.WriteAsync(transport, default);
        transport.AsyncWrites.Should().BeGreaterThan((int)(destination.Length / (64 * 1024)));
        transport.LargestWrite.Should().BeLessThan(64 * 1024);
        destination.Length.Should().BeGreaterThan(1024 * 1024);
        var conversationReads = counter.Commands.Where(c => c.Sql.Contains("\"ConversationTurns\"", StringComparison.Ordinal)).ToArray();
        conversationReads.Should().HaveCount(101);
        counter.Commands.Where(c => c.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal)).Should().ContainSingle("one read holds the logs of every habit");
        conversationReads.Should().OnlyContain(c => c.Sql.Contains("LIMIT", StringComparison.Ordinal));
        foreach (var read in conversationReads)
            read.Sql[read.Sql.IndexOf("ORDER BY", StringComparison.Ordinal)..].Should().Contain("\"Id\"");
        using var actual = JsonDocument.Parse(destination.ToArray());
        var expected = JsonSerializer.SerializeToElement(original.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var property in expected.EnumerateObject().Where(p => p.Name != "exportedAtUtc"))
        {
            if (duplicateSortKeys && property.Name == "conversations")
                actual.RootElement.GetProperty(property.Name).EnumerateArray().Select(row => row.GetProperty("turnId").GetGuid())
                    .Should().BeEquivalentTo(property.Value.EnumerateArray().Select(row => row.GetProperty("turnId").GetGuid()));
            else JsonElement.DeepEquals(property.Value, actual.RootElement.GetProperty(property.Name)).Should().BeTrue(property.Name);
        }
        db.ChangeTracker.Entries().Where(entry => entry.Entity is not User).Should().BeEmpty();
    }

    /// <summary>One habit with more history than one read holds sits between two others, so a read ends inside it and the next one starts there.</summary>
    [Fact]
    public async Task Export_KeepsEveryLogInOrderWhenAHistoryIsLongerThanOneRead()
    {
        var counter = new CountingDbCommandInterceptor();
        using var factory = new SqliteOrbitDbContextFactory(counter);
        var db = factory.Context;
        var user = User.Create("Export", "export-long@example.test").Value;
        db.Users.Add(user);
        var goal = Goal.Create(new Goal.CreateGoalParams(user.Id, "Read", 100, "pages")).Value;
        db.Goals.Add(goal);
        db.GoalProgressLogs.AddRange(GoalProgressLog.Create(goal.Id, 0, 10, "First"), GoalProgressLog.Create(goal.Id, 10, 20, "Second"));
        var start = new DateOnly(2000, 1, 1);
        var habits = Enumerable.Range(0, 3).Select(index => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id,
            "Read " + index, FrequencyUnit.Day, 1, start)).Value).OrderBy(habit => habit.Id.ToString("D"), StringComparer.Ordinal).ToArray();
        db.Habits.AddRange(habits);
        var counts = new[] { 3, 6000, 4 };
        for (var index = 0; index < habits.Length; index++)
            for (var row = 0; row < counts[index]; row++)
                db.HabitLogs.Add(HabitLog.FromScheduleRead(Guid.NewGuid(), habits[index].Id, start.AddDays(row / 2), 1, row % 2, DateTime.UtcNow));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var repos = Repositories(db);
        var dates = Substitute.For<IUserDateService>();
        dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(start);
        var progress = Substitute.For<IGoalProgressReadSyncer>();
        progress.ComputeFreshValuesAsync(user.Id, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<Guid, int>());
        var original = await new ExportUserDataQueryHandler(repos, dates, progress).Handle(new(user.Id), default);
        var result = await new StreamUserDataQueryHandler(repos, dates, progress).Handle(new(user.Id), default);
        counter.Reset();
        using var destination = new MemoryStream();

        await result.Value.WriteAsync(destination, default);

        using var actual = JsonDocument.Parse(destination.ToArray());
        var expected = JsonSerializer.SerializeToElement(original.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var name in new[] { "habits", "goals" })
            Normalize(actual.RootElement.GetProperty(name)).Should().Equal(Normalize(expected.GetProperty(name)));
        foreach (var habit in actual.RootElement.GetProperty("habits").EnumerateArray())
            habit.GetProperty("logs").EnumerateArray().Select(log => log.GetProperty("date").GetString()).Should().BeInAscendingOrder(StringComparer.Ordinal);
        counter.Commands.Count(c => c.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal)).Should().Be(2);
        counter.Commands.Count(c => c.Sql.Contains("\"GoalProgressLogs\"", StringComparison.Ordinal)).Should().Be(1);
    }

    /// <summary>Each parent as a text with sorted fields and sorted logs, because the other export gives no order to two logs of one date.</summary>
    private static List<string> Normalize(JsonElement parents) => parents.EnumerateArray().Select(parent =>
        string.Join('|', parent.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => property.Name is "logs" or "progressLogs"
            ? string.Join(',', property.Value.EnumerateArray().Select(row => row.GetRawText()).Order(StringComparer.Ordinal))
            : property.Value.GetRawText()))).Order(StringComparer.Ordinal).ToList();

    private static ExportUserDataRepositories Repositories(OrbitDbContext db) =>
        new(new GenericRepository<User>(db), new GenericRepository<Habit>(db),
            new GenericRepository<HabitLog>(db), new GenericRepository<Goal>(db), new GenericRepository<GoalProgressLog>(db),
            new GenericRepository<Tag>(db), new GenericRepository<Notification>(db), new GenericRepository<ChecklistTemplate>(db),
            new GenericRepository<UserAchievement>(db), new GenericRepository<StreakFreeze>(db), new GenericRepository<Referral>(db),
            new GenericRepository<ApiKey>(db), new GenericRepository<ProactiveItem>(db), new GenericRepository<NotionConnection>(db),
            new GenericRepository<NotionTask>(db), new GenericRepository<ConversationTurn>(db), new GenericRepository<ConversationOffer>(db));
}
