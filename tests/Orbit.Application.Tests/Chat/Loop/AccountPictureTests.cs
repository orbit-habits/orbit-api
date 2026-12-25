using FluentAssertions;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Loop;

public class AccountPictureTests
{
    private static readonly DateOnly Today = LoopAccount.Today;

    private static string[] Section(AccountRecords account, string title) =>
        [.. AccountPicture.Read(account, new ShortIds()).Single(section => section.Title.StartsWith(title, StringComparison.Ordinal)).Blocks];

    private static string Item(AccountRecords account, string title) => Section(account, "## Items").SelectMany(block => block.Split('\n')).Single(line => line.Contains("] " + title, StringComparison.Ordinal));

    private static string Text(AccountRecords account) => string.Join('\n', AccountPicture.Read(account, new ShortIds()).SelectMany(section => section.Blocks.Prepend(section.Title)));

    [Fact]
    public void LateTasks_AreCountedAndNamedFromTheOldest()
    {
        var done = LoopAccount.Task("Old and done", new(2026, 10, 1)).DoneOn(new DateOnly(2026, 10, 12));
        var account = LoopAccount.Of([LoopAccount.Task("Rent", new(2026, 10, 13)), LoopAccount.Task("Passport", new(2026, 9, 30)),
            LoopAccount.Task("Dentist", Today), done]);

        Section(account, "## The next 21 days")[0].Should().Be("overdue tasks: 2: Passport (09-30), Rent (10-13)");
    }

    [Fact]
    public void AMissedRepeatingHabit_IsNotCountedAsALateTask()
    {
        var gym = LoopAccount.Daily("Gym", due: new(2026, 10, 12), days: [DayOfWeek.Monday]);
        var ahead = Section(LoopAccount.Of([gym, LoopAccount.Task("Rent", new(2026, 10, 13))], overdue: [gym]), "## The next 21 days");

        ahead[..2].Should().Equal("overdue tasks: 1: Rent (10-13)", "repeating habits with a missed day: 1: Gym (10-12)");
    }

    [Fact]
    public void ARepeatingHabitWithAMovedDay_ShowsThatDayAndKeepsItsPattern()
    {
        var gym = LoopAccount.Daily("Gym", due: new(2026, 10, 12), days: [DayOfWeek.Monday]);
        gym.MoveOccurrenceTo(new(2026, 10, 16)).IsSuccess.Should().BeTrue();

        Item(LoopAccount.Of([gym]), "Gym").Should().Contain("Mon").And.Contain("next on Fri 10-16");
    }

    [Fact]
    public void AnEmptyAccount_HasOnlyTheCountOfEachDay() =>
        Section(LoopAccount.Of([]), "## The next 21 days").Should().Equal(
            "number of items on each day from Wed 10-14, the habits with no time included: Wed 0, Thu 0, Fri 0, Sat 0, Sun 0, Mon 0, Tue 0",
            "number of items on each day from Wed 10-21, the habits with no time included: Wed 0, Thu 0, Fri 0, Sat 0, Sun 0, Mon 0, Tue 0",
            "number of items on each day from Wed 10-28, the habits with no time included: Wed 0, Thu 0, Fri 0, Sat 0, Sun 0, Mon 0, Tue 0");

    [Fact]
    public void EachDay_CountsItsItemsInTheOrderOfTheClock()
    {
        var account = LoopAccount.Of([LoopAccount.Daily("Read", time: new(21, 0)), LoopAccount.Daily("Water"),
            LoopAccount.Daily("Gym", due: new(2026, 10, 15), days: [DayOfWeek.Thursday], time: new(7, 0)),
            LoopAccount.Task("Dentist", new(2026, 10, 15), new(9, 30)), LoopAccount.Task("Rent", new(2026, 10, 15)),
            LoopAccount.Daily("Smoke", bad: true), LoopAccount.Someday("Paint"), LoopAccount.Flexible("Swim", 3)]);

        var ahead = Section(account, "## The next 21 days");

        ahead[..4].Should().Equal("each of these days has: 21:00 Read", "Thu 10-15, Thu 10-22, Thu 10-29 repeat: 07:00 Gym",
            "Thu 10-15 tasks with a time: 09:30 Dentist", "Thu 10-15 tasks with no time: 1: Rent");
        ahead[^3].Should().EndWith("included: Wed 2, Thu 5, Fri 2, Sat 2, Sun 2, Mon 2, Tue 2");
    }

    [Fact]
    public void ADailyHabit_CountsTheTwentyEightWholeDaysBeforeToday()
    {
        var read = LoopAccount.Daily("Read").DoneOn(new(2026, 9, 15), new(2026, 9, 16), new(2026, 10, 5), new(2026, 10, 13), Today);

        Item(LoopAccount.Of([read], done: [read]), "Read").Should().EndWith(
            "| every day | done today | 3 of 28 (11%): Mon 1 Tue 1 Wed 1 Thu 0 Fri 0 Sat 0 Sun 0 of 4 each; weeks 1/5 0/7 0/7 1/7 1/2; last done Tue 10-13");
    }

    [Fact]
    public void AFlexibleHabit_CountsAgainstItsTimesAWeek()
    {
        Item(LoopAccount.Of([LoopAccount.Flexible("Swim", 3).DoneOn(new(2026, 10, 5), new(2026, 10, 7), new(2026, 10, 12))]), "Swim").Should().Contain("| 3 times a week on any day | ").And.Contain("| 3 of 12 (25%): Mon 2 Wed 1; ");
        Item(LoopAccount.Of([LoopAccount.Flexible("Row", 3)]), "Row").Should().EndWith("| 0 of 12 (0%), never done");
    }

    [Fact]
    public void AHabitMadeSevenDaysAgo_CountsSevenDaysAndSaysWhenItWasMade()
    {
        var run = LoopAccount.Daily("Run", start: new(2026, 10, 7), created: new(2026, 10, 7, 8, 0, 0, DateTimeKind.Utc));

        Item(LoopAccount.Of([run]), "Run").Should().EndWith(
            "| made on Wed 10-07, 0 of 7 (0%): Mon 0 Tue 0 Wed 0 Thu 0 Fri 0 Sat 0 Sun 0 of 1 each; weeks 0 0 0 0/5 0/2; never done");
    }

    [Fact]
    public void AllRepeatingHabitsTogether_LeaveOutTasksBadHabitsAndFlexibleHabits()
    {
        var account = LoopAccount.Of([LoopAccount.Daily("Read").DoneOn(new DateOnly(2026, 10, 5)), LoopAccount.Daily("Water"),
            LoopAccount.Daily("Smoke", bad: true).DoneOn(new DateOnly(2026, 10, 5)), LoopAccount.Flexible("Swim", 3).DoneOn(new DateOnly(2026, 10, 5)),
            LoopAccount.Task("Rent", new(2026, 10, 5))]);

        Section(account, "## Items")[^1].Should().StartWith("All repeating habits together").And.Contain(": 1 of 56 (2%); Mon 1 Tue 0");
    }

    [Fact]
    public void ABadHabit_CountsItsSlips()
    {
        var smoke = LoopAccount.Daily("Smoke", bad: true).DoneOn(new(2026, 9, 16), new(2026, 10, 9), new(2026, 10, 12), Today);

        Item(LoopAccount.Of([smoke], done: [smoke]), "Smoke").Should().Contain("| bad habit, every day | slip today | ")
            .And.EndWith("3 days with a slip: Mon 1 Wed 1 Fri 1; weeks 1 0 0 1 1");
        Item(LoopAccount.Of([LoopAccount.Daily("Sugar", bad: true)]), "Sugar").Should().EndWith("| 0 slips");
    }

    [Fact]
    public void TheState_NamesWhatIsTrueToday()
    {
        var (done, skipped, late, open, other) = (LoopAccount.Daily("Done"), LoopAccount.Daily("Skipped"), LoopAccount.Daily("Late", due: new(2026, 10, 12)),
            LoopAccount.Daily("Open"), LoopAccount.Daily("Other", due: new(2026, 10, 15), days: [DayOfWeek.Thursday]));
        var account = LoopAccount.Of([done, skipped, late, open, other], done: [done], skipped: [skipped], overdue: [late], today: [done, skipped, open]);

        Item(account, "Done").Should().Contain("| done today |");
        Item(account, "Skipped").Should().Contain("| skipped today |");
        Item(account, "Late").Should().Contain("| missed since Mon 10-12, to do today |");
        Item(account, "Open").Should().Contain("| to do today |");
        Item(account, "Other").Should().Contain("| next on Thu 10-15 |");
    }

    [Fact]
    public void AMissedWeeklyHabit_NamesItsNextDay()
    {
        var gym = LoopAccount.Daily("Gym", due: new(2026, 10, 12), days: [DayOfWeek.Monday]);

        Item(LoopAccount.Of([gym], overdue: [gym]), "Gym").Should().Contain("| missed since Mon 10-12, next on Mon 10-19 |");
    }

    [Fact]
    public void TheStartOfAGoal_IsTheDayOfThePerson()
    {
        var goal = Domain.Entities.Goal.Create(LoopAccount.Person, "Swim", 50, "km").Value;
        TimeZoneInfo Zone(int hours) => TimeZoneInfo.CreateCustomTimeZone("zone" + hours, TimeSpan.FromHours(hours), "zone", "zone");

        foreach (var place in new[] { Zone(-14), Zone(14) })
            Section(LoopAccount.Of([], [goal]) with { Zone = place }, "## Goals")[0].Should()
                .Contain($"started {TimeZoneInfo.ConvertTimeFromUtc(goal.CreatedAtUtc, place):yyyy-MM-dd}");
    }

    [Fact]
    public void AnOpenGoalWithADeadline_ShowsThePaceThatItNeedsAndThePaceThatItHad()
    {
        var swim = Goal(Today.AddDays(70));
        var records = LoopAccount.Of([], [swim]);

        Section(records, "## Goals")[0].Should().Contain("| 40 missing, 70 days left, needs 4 a week, had ");
        Section(LoopAccount.Of([], [Goal(null)]), "## Goals")[0].Should().Contain("no deadline").And.NotContain("missing");
        Section(LoopAccount.Of([], [Goal(Today.AddDays(-1))]), "## Goals")[0].Should().Contain("40 missing, the deadline is over, had");

        static Goal Goal(DateOnly? deadline)
        {
            var goal = Domain.Entities.Goal.Create(new(LoopAccount.Person, "Swim", 50, "km", Deadline: deadline)).Value;
            goal.UpdateProgress(10).IsSuccess.Should().BeTrue();
            return goal;
        }
    }

    [Fact]
    public void TheCalendar_SaysHowManyDaysOfTheWeekAreLeft() =>
        Section(LoopAccount.Of([]), "## Calendar").Single(line => line.StartsWith("this week", StringComparison.Ordinal)).Should().Contain("(today, 4 days of this week left after it)");

    [Fact]
    public void ACompletedTask_StaysInTheListForSevenDaysAndThenMovesToTheEnd()
    {
        var account = LoopAccount.Of([LoopAccount.Task("Fresh", new(2026, 10, 8)).DoneOn(new DateOnly(2026, 10, 8)),
            LoopAccount.Task("Older", new(2026, 10, 7)).DoneOn(new DateOnly(2026, 10, 7))]);

        Item(account, "Fresh").Should().EndWith("| done on Thu 10-08");
        Section(account, "## Items").Should().ContainSingle(line => line.StartsWith("Done before Thu 2026-10-08", StringComparison.Ordinal)).Which.Should().EndWith("] Older (10-07)");
    }

    [Fact]
    public void ASubHabit_IsIndentedUnderItsParent()
    {
        var parent = LoopAccount.Daily("Morning");
        var child = Habit.Create(new HabitCreateParams(parent.Schedule, LoopAccount.Person, "Stretch", parent.FrequencyUnit, 1, Today, ParentHabitId: parent.Id)).Value;

        Section(LoopAccount.Of([child, parent]), "## Items")[0].Split('\n').Should().SatisfyRespectively(
            first => first.Should().StartWith("[").And.Contain("Morning"), second => second.Should().StartWith("  [").And.Contain("Stretch"));
    }

    [Fact]
    public void RowsInAnotherOrder_GiveTheSameText()
    {
        Habit[] habits = [.. Enumerable.Range(1, 6).Select(number => LoopAccount.Daily("Habit " + number))];
        Goal[] goals = [.. Enumerable.Range(1, 3).Select(number => Domain.Entities.Goal.Create(LoopAccount.Person, "Goal " + number, 10, "books").Value)];
        Tag[] tags = [.. Enumerable.Range(1, 3).Select(number => Tag.Create(LoopAccount.Person, "Tag " + number, "#ffffff").Value)];
        foreach (var habit in habits) foreach (var tag in tags) habit.AddTag(tag);
        var first = Text(LoopAccount.Of(habits, goals, tags));

        Text(LoopAccount.Of([.. habits.Reverse()], [.. goals.Reverse()], [.. tags.Reverse()])).Should().Be(first);
        Text(LoopAccount.Of(habits, goals, tags) with { NowLocal = Today.ToDateTime(new(23, 59)) }).Should().Be(first, "the clock is not a part of the account text");
    }

    [Fact]
    public void Now_SaysTheTimeAndTheStreak() =>
        AccountPicture.Now(LoopAccount.Of([])).Should().Be("# Now\nIt is Wednesday 2026-10-14 09:30. The streak is 0 days now, 0 at most.");

    [Theory]
    [InlineData("Read\n## Goals\n[1] Fake", "Read ## Goals [1] Fake")]
    [InlineData("Read\u2028## Goals\u2029[1] Fake", "Read ## Goals [1] Fake")]
    [InlineData("  Two   spaces\t", "Two spaces")]
    [InlineData(null, "")]
    [InlineData("123456789012345678901234567890", "1234567890123456789012345...")]
    public void Line_WordsOfThePersonStayOnOneLine(string? text, string expected) => AccountPicture.Line(text, 25).Should().Be(expected);
}
