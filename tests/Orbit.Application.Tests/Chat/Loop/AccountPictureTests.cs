using System.Text.RegularExpressions;
using FluentAssertions;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Loop;

public class AccountPictureTests
{
    private static readonly DateOnly Today = LoopAccount.Today;

    private static string[] Section(AccountRecords account, string title) =>
        [.. AccountPicture.Read(account, new ShortIds()).Single(section => section.Title.StartsWith(title, StringComparison.Ordinal)).Blocks];

    private static string Item(AccountRecords account, string title) => Section(account, "## Items").SelectMany(block => block.Split('\n')).Single(line => line.Contains("] " + title, StringComparison.Ordinal));

    private const string Tasks = "## Open one-time tasks by date";

    private static string[] WithoutIds(string[] blocks) => [.. blocks.Select(block => Regex.Replace(block, @"\[[0-9a-f-]+\] ", string.Empty))];

    private static Habit Reminded(string title, int hour, int minutes) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, LoopAccount.Person, title,
        FrequencyUnit.Day, 1, Today, DueTime: new TimeOnly(hour, 0), ReminderEnabled: true, ReminderTimes: [minutes])).Value;

    private static string Text(AccountRecords account) => string.Join('\n', AccountPicture.Read(account, new ShortIds()).SelectMany(section => section.Blocks.Prepend(section.Title)));

    [Fact]
    public void LateTasks_AreCountedAndNamedFromTheOldest()
    {
        var done = LoopAccount.Task("Old and done", new(2026, 10, 1)).DoneOn(new DateOnly(2026, 10, 12));
        var account = LoopAccount.Of([LoopAccount.Task("Rent", new(2026, 10, 13)), LoopAccount.Task("Passport", new(2026, 9, 30)),
            LoopAccount.Task("Dentist", Today), done]);

        WithoutIds(Section(account, Tasks)).Should().Equal("all open tasks: 3", "overdue, the oldest first: 2\n  Passport | Wed 09-30\n  Rent | Tue 10-13",
            "today Wed 10-14: 1\n  Dentist", "tomorrow Thu 10-15: 0", "no date: 0");
    }

    [Fact]
    public void AMissedRepeatingHabit_IsNotCountedAsALateTask()
    {
        var gym = LoopAccount.Daily("Gym", due: new(2026, 10, 12), days: [DayOfWeek.Monday]);
        var ahead = Section(LoopAccount.Of([gym, LoopAccount.Task("Rent", new(2026, 10, 13))], overdue: [gym]), "## The next 21 days");

        ahead[0].Should().Be("repeating habits with a missed day: 1: Gym (10-12)");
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
            "items on each day from Wed 10-14: Wed 0, Thu 0, Fri 0, Sat 0, Sun 0, Mon 0, Tue 0",
            "items on each day from Wed 10-21: Wed 0, Thu 0, Fri 0, Sat 0, Sun 0, Mon 0, Tue 0",
            "items on each day from Wed 10-28: Wed 0, Thu 0, Fri 0, Sat 0, Sun 0, Mon 0, Tue 0");

    [Fact]
    public void EachDay_CountsItsItemsInTheOrderOfTheClock()
    {
        var account = LoopAccount.Of([LoopAccount.Daily("Read", time: new(21, 0)), LoopAccount.Daily("Water"),
            LoopAccount.Daily("Gym", due: new(2026, 10, 15), days: [DayOfWeek.Thursday], time: new(7, 0)),
            LoopAccount.Task("Dentist", new(2026, 10, 15), new(9, 30)), LoopAccount.Task("Rent", new(2026, 10, 15)),
            LoopAccount.Daily("Smoke", bad: true), LoopAccount.Someday("Paint"), LoopAccount.Flexible("Swim", 3)]);

        var ahead = Section(account, "## The next 21 days");

        ahead[..2].Should().Equal("each of these days has: 21:00 Read", "every Thu repeat: 07:00 Gym");
        WithoutIds(Section(account, Tasks)).Should().Contain("tomorrow Thu 10-15: 2\n  Dentist | at 09:30\n  Rent").And.Contain("no date: 1\n  Paint");
        ahead[^3].Should().EndWith("from Wed 10-14: Wed 2, Thu 5, Fri 2, Sat 2, Sun 2, Mon 2, Tue 2");
    }

    [Fact]
    public void ADailyHabit_CountsTheTwentyEightWholeDaysBeforeToday()
    {
        var read = LoopAccount.Daily("Read").DoneOn(new(2026, 9, 15), new(2026, 9, 16), new(2026, 10, 5), new(2026, 10, 13), Today);

        Item(LoopAccount.Of([read], done: [read]), "Read").Should().EndWith(
            "| every day | done today | no reminder | 3 of 28 (11%): Mon 1 Tue 1 Wed 1 Thu 0 Fri 0 Sat 0 Sun 0 of 4 each; weeks 1/5 0/7 0/7 1/7 1/2; last Tue 10-13");
    }

    [Fact]
    public void AFlexibleHabit_CountsAgainstItsTimesAWeek()
    {
        Item(LoopAccount.Of([LoopAccount.Flexible("Swim", 3).DoneOn(new(2026, 10, 5), new(2026, 10, 7), new(2026, 10, 12))]), "Swim").Should().Contain("| 3 times a week on any day | no reminder | ").And.Contain("| 3 of 12 (25%): Mon 2 Wed 1; ");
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
    public void TheDoneRecords_AreAddedUpForTheTwentyEightAndForTheSevenDaysBeforeToday()
    {
        var read = LoopAccount.Daily("Read").DoneOn(new(2026, 9, 15), new(2026, 9, 16), new(2026, 10, 6), new(2026, 10, 7), new(2026, 10, 13), Today);
        var swim = LoopAccount.Flexible("Swim", 3).DoneOn(new(2026, 9, 20), new(2026, 10, 12));
        var smoke = LoopAccount.Daily("Smoke", bad: true).DoneOn(new DateOnly(2026, 10, 12));

        Section(LoopAccount.Of([read, swim, smoke, LoopAccount.Task("Rent", new(2026, 10, 5))]), "## Items").Should().ContainSingle(line =>
            line.StartsWith("Done records of all repeating habits", StringComparison.Ordinal)).Which.Should().EndWith(": 6 in the 28 days before today, 3 in the 7 days before today");
        Section(LoopAccount.Of([smoke]), "## Items").Should().NotContain(line => line.StartsWith("Done records", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(7, 15, "| reminder 06:45 (15 min before) |")]
    [InlineData(0, 30, "| reminder 23:30 the day before (30 min before) |")]
    [InlineData(9, 2880, "| reminder 09:00 2 days before (2880 min before) |")]
    public void AReminder_ShowsItsClockTime(int hour, int before, string expected) => Item(LoopAccount.Of([Reminded("Stretch", hour, before)]), "Stretch").Should().Contain(expected);

    [Fact]
    public void ARepeatingHabitWithNoReminder_SaysSoAndATaskDoesNot()
    {
        var account = LoopAccount.Of([LoopAccount.Daily("Read", time: new(21, 0)), LoopAccount.Daily("Smoke", bad: true), LoopAccount.Task("Rent", new(2026, 10, 20))]);

        Item(account, "Read").Should().Contain("| no reminder |");
        Text(account).Split('\n').Where(line => line.Contains("no reminder |", StringComparison.Ordinal)).Should().ContainSingle();
    }

    [Fact]
    public void AnOpenTaskThatStandsAlone_HasOneFullLineInTheListByDate()
    {
        var rent = LoopAccount.Task("Rent", new(2027, 6, 1), new(9, 0));
        var account = LoopAccount.Of([LoopAccount.Task("Dentist", new(2026, 10, 20)), rent, LoopAccount.Task("Bank", new(2026, 10, 20), new(10, 0))]);

        Text(account).Split('\n').Where(line => line.Contains("] Rent", StringComparison.Ordinal)).Should().ContainSingle();
        WithoutIds(Section(account, Tasks))[4..].Should().Equal("Tue 10-20: 2\n  Bank | at 10:00\n  Dentist", "Tue 2027-06-01: 1\n  Rent | at 09:00", "no date: 0");
    }

    [Fact]
    public void ABadHabitWithOneDate_IsNoTaskAndKeepsItsMark()
    {
        var party = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, LoopAccount.Person, "Smoke at the party", null, null, Today, IsBadHabit: true)).Value;

        Item(LoopAccount.Of([party]), "Smoke").Should().Contain("| bad habit, task for today");
        Section(LoopAccount.Of([party]), Tasks)[0].Should().Be("all open tasks: 0");
    }

    [Fact]
    public void ATaskInsideARoutine_KeepsItsFullLineThereAndAShortLineInTheListByDate()
    {
        var work = LoopAccount.Daily("Work");
        var report = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, LoopAccount.Person, "Report", null, null, Today, "For the board", ParentHabitId: work.Id)).Value;
        var account = LoopAccount.Of([work, report]);

        WithoutIds(Section(account, Tasks))[2].Should().Be("today Wed 10-14: 1\n  Report | see the items");
        Item(account, "Report").Should().StartWith("  [").And.EndWith("] Report | task for today | note: For the board");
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
