using FluentAssertions;
using NSubstitute;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Persistence;

namespace Orbit.Infrastructure.Tests.Persistence;

/// <summary>A note is encrypted, so an answer that has no note must not read one, and its statements must not follow the account size.</summary>
public partial class SlimAnswerReadTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private static async Task SameForSmallAndLarge(Func<Account, Task> read)
    {
        (await Statements(60, read)).Should().Be(await Statements(3, read));
    }

    private static async Task<int> Statements(int count, Func<Account, Task> read)
    {
        using var account = await Account.Create(count);
        await read(account);
        account.Counter.Commands.Where(command => command.Sql.Contains("\"HabitLogs\"", StringComparison.Ordinal))
            .Should().NotBeEmpty().And.OnlyContain(command => !command.Sql.Contains("\"Note\"", StringComparison.Ordinal));
        return account.Counter.CommandCount;
    }

    private sealed class Account : IDisposable
    {
        private readonly SqliteOrbitDbContextFactory _factory;

        private Account(SqliteOrbitDbContextFactory factory, CountingDbCommandInterceptor counter, User user, Goal goal)
        {
            _factory = factory;
            Counter = counter;
            User = user;
            Goal = goal;
            Dates.GetUserTodayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(Today);
            Dates.GetUserWeekStartDayAsync(user.Id, Arg.Any<CancellationToken>()).Returns(1);
            Dates.GetUserTimeZoneAsync(user.Id, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        }

        public CountingDbCommandInterceptor Counter { get; }
        public User User { get; }
        public IUserDateService Dates { get; } = Substitute.For<IUserDateService>();
        public IRepeatReminderReader Reminders { get; } = Substitute.For<IRepeatReminderReader>();
        public OrbitDbContext Database => _factory.Context;
        public IReadOnlyList<Habit> Habits { get; private set; } = [];
        public Goal Goal { get; }

        public IGenericRepository<T> Repository<T>() where T : Entity => new GenericRepository<T>(Database);

        public static async Task<Account> Create(int count)
        {
            var counter = new CountingDbCommandInterceptor();
            var factory = new SqliteOrbitDbContextFactory(counter);
            var user = User.Create("Slim", "slim@example.test").Value;
            user.SetReferralCode("ABCD2345");
            var goal = Goal.Create(new Goal.CreateGoalParams(user.Id, "Finish", 500, "times", "Goal text")).Value;
            var account = new Account(factory, counter, user, goal);
            var habits = new List<Habit>();
            for (var index = 0; index < count; index++)
            {
                var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, user.Id, "Habit " + index, FrequencyUnit.Day, 1,
                    Today.AddDays(-9), ParentHabitId: index is 1 or 2 ? habits[0].Id : null, Position: index)).Value;
                for (var day = 0; day < 5; day++)
                    habit.Log(Today.AddDays(-day), "Private note", advanceDueDate: false).IsSuccess.Should().BeTrue();
                habit.AddGoal(account.Goal);
                habits.Add(habit);
            }
            factory.Context.Users.Add(user);
            factory.Context.Habits.AddRange(habits);
            await factory.Context.SaveChangesAsync();
            factory.Context.ChangeTracker.Clear();
            counter.Reset();
            account.Habits = habits;
            return account;
        }

        public void Dispose() => _factory.Dispose();
    }
}
