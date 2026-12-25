using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat.Tools;

public partial class CreateHabitToolTests
{
    private readonly IGenericRepository<Habit> _habitRepo = Substitute.For<IGenericRepository<Habit>>();
    private readonly IGenericRepository<Tag> _tagRepo = Substitute.For<IGenericRepository<Tag>>();
    private readonly IGenericRepository<Goal> _goalRepo = Substitute.For<IGenericRepository<Goal>>();
    private readonly IUserDateService _userDateService = Substitute.For<IUserDateService>();
    private readonly IPayGateService _payGate = Substitute.For<IPayGateService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly CreateHabitTool _tool;

    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 4, 3);

    public CreateHabitToolTests()
    {
        _tool = new CreateHabitTool(_userDateService, Orbit.Tests.Shared.HabitToolCommandMediator.Create(_habitRepo, _tagRepo, _goalRepo, _userDateService, _payGate, _unitOfWork));
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        _payGate.CanCreateHabits(UserId, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _payGate.CanUseSlipAlerts(UserId, Arg.Any<CancellationToken>()).Returns(Result.Success());
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<ToolResult>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var operation = call.ArgAt<Func<CancellationToken, Task<ToolResult>>>(0);
                return operation(call.ArgAt<CancellationToken>(1));
            });
    }

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(CreateHabitTool), "", MemberType = typeof(OptionalParameterCases))]
    public async Task OptionalNull_CreatesSameHabitAsAbsent(string field)
    {
        var saved = new List<Habit>();
        await _habitRepo.AddAsync(Arg.Do<Habit>(saved.Add), Arg.Any<CancellationToken>());
        (await Execute("""{"title":"Read","due_date":"2027-01-01"}""")).Success.Should().BeTrue();
        var baseline = OptionalParameterCases.HabitState(saved.Single());
        saved.Clear();
        var body = new Dictionary<string, object?> { ["title"] = "Read", ["due_date"] = "2027-01-01", [field] = null };
        if (field == "due_date") body.Remove("due_date");
        if (field == "due_date")
        {
            saved.Clear();
            (await Execute("""{"title":"Read"}""")).Success.Should().BeTrue();
            baseline = OptionalParameterCases.HabitState(saved.Single());
            saved.Clear();
            body[field] = null;
        }
        (await Execute(JsonSerializer.Serialize(body))).Success.Should().BeTrue();
        OptionalParameterCases.HabitState(saved.Single()).Should().Be(baseline);
    }

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(CreateHabitTool), "sub_habits.items", MemberType = typeof(OptionalParameterCases))]
    public async Task OptionalNull_ChildInheritsLikeAbsent(string field)
    {
        var saved = new List<Habit>();
        await _habitRepo.AddAsync(Arg.Do<Habit>(saved.Add), Arg.Any<CancellationToken>());
        var child = new Dictionary<string, object?> { ["title"] = "Child" };
        object Body() => new
        {
            title = "Parent",
            frequency_unit = "Day",
            frequency_quantity = 1,
            days = new[] { "Monday" },
            interval_weeks = 2,
            sub_habits = new[] { child }
        };
        (await Execute(JsonSerializer.Serialize(Body()))).Success.Should().BeTrue();
        var baseline = OptionalParameterCases.HabitState(saved.Single(habit => habit.ParentHabitId is not null));
        saved.Clear();
        child[field] = null;
        (await Execute(JsonSerializer.Serialize(Body()))).Success.Should().BeTrue();
        OptionalParameterCases.HabitState(saved.Single(habit => habit.ParentHabitId is not null)).Should().Be(baseline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidRelativeReminders_FailBeforeCreatingParentOrChild(bool onChild)
    {
        const string fields = "\"relative_reminders\":[{\"minutes_before\":30,\"when\":\"same_day\",\"time\":\"08:00\"}]";
        var json = onChild
            ? $$"""{"title":"Parent","frequency_unit":"Day","sub_habits":[{"title":"Child",{{fields}}}]}"""
            : $$"""{"title":"Parent","frequency_unit":"Day",{{fields}}}""";
        var result = await Execute(json);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("relative_reminders");
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InlineChildTags_AreStoredOnChild()
    {
        var result = await Execute("""{"title":"Read","sub_habits":[{"title":"Book","tag_names":["Health"]}]}""");
        result.Success.Should().BeTrue();
        AddedHabits().Single(h => h.ParentHabitId != null).Tags.Should().ContainSingle().Which.Name.Should().Be("Health");
    }

    [Fact]
    public async Task IsGeneral_IsStoredAndInheritedByInlineChildren()
    {
        var result = await Execute("""{"title":"Read","is_general":true,"sub_habits":[{"title":"Book"}]}""");
        result.Success.Should().BeTrue();
        var habits = _habitRepo.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "AddAsync")
            .Select(c => (Habit)c.GetArguments()[0]!).ToList();
        habits.Should().HaveCount(2).And.OnlyContain(h => (h.Schedule == HabitSchedule.General));
    }

    [Theory]
    [InlineData("due_time", "\"09:00\"")]
    [InlineData("due_end_time", "\"15:00\"")]
    [InlineData("reminder_enabled", "true")]
    [InlineData("reminder_times", "[30]")]
    [InlineData("slip_alert_enabled", "true")]
    [InlineData("end_date", "\"2026-12-31\"")]
    [InlineData("is_flexible", "true")]
    [InlineData("scheduled_reminders", "[{\"when\":\"same_day\",\"time\":\"08:00\"}]")]
    [InlineData("relative_reminders", "[{\"minutes_before\":30}]")]
    public async Task InlineChildren_StoreDomainFields(string field, string value)
    {
        var extraTime = field == "relative_reminders" ? ",\"due_time\":\"09:00\"" : "";
        var result = await Execute($$"""{"title":"Read","frequency_unit":"Week","frequency_quantity":3,"sub_habits":[{"title":"Book","{{field}}":{{value}}{{extraTime}}}]}""");
        result.Success.Should().BeTrue();
        var child = _habitRepo.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "AddAsync")
            .Select(c => (Habit)c.GetArguments()[0]!).Single(h => h.ParentHabitId != null);
        switch (field)
        {
            case "due_time": child.DueTime.Should().Be(new TimeOnly(9, 0)); break;
            case "due_end_time": child.DueEndTime.Should().Be(new TimeOnly(15, 0)); break;
            case "reminder_enabled": child.ReminderEnabled.Should().BeTrue(); break;
            case "reminder_times": child.ReminderTimes.Should().Equal(30); break;
            case "slip_alert_enabled": child.SlipAlertEnabled.Should().BeTrue(); break;
            case "end_date": child.EndDate.Should().Be(new DateOnly(2026, 12, 31)); break;
            case "is_flexible": (child.Schedule == HabitSchedule.Flexible).Should().BeTrue(); break;
            case "scheduled_reminders": child.ScheduledReminders.Should().ContainSingle(); break;
            case "relative_reminders": child.RelativeReminders.Should().ContainSingle(); break;
        }
    }

    [Fact]
    public async Task SuccessfulCreation_ReturnsSuccessWithTitleAndId()
    {
        var result = await Execute("""{"title": "Water"}""");

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Water");
        result.EntityId.Should().NotBeNullOrEmpty();
        await _habitRepo.Received(1).AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).AcquireAdvisoryLockAsync(
            HabitCeilingLock.ForUser(UserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingTitle_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("title is required");
    }

    [Fact]
    public async Task EmptyTitle_ReturnsError()
    {
        var result = await Execute("""{"title": "  "}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("title is required");
    }

    [Fact]
    public async Task WithIntervalWeeks_CreatesAlternatingWeekHabit()
    {
        var result = await Execute("""{"title": "Exercise", "frequency_unit": "Day", "frequency_quantity": 1, "interval_weeks": 2}""");

        result.Success.Should().BeTrue();
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(habit => habit.IntervalWeeks == 2),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithInlineSubHabit_InheritsParentIntervalSchedule()
    {
        var addedHabits = new List<Habit>();
        _habitRepo.AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                addedHabits.Add(call.Arg<Habit>());
                return Task.CompletedTask;
            });

        var result = await Execute("""
        {
            "title": "Alternating routine",
            "frequency_unit": "Day",
            "frequency_quantity": 1,
            "interval_weeks": 2,
            "sub_habits": [{"title": "Child"}]
        }
        """);

        result.Success.Should().BeTrue();
        var parent = addedHabits.Single(habit => habit.ParentHabitId is null);
        var child = addedHabits.Single(habit => habit.ParentHabitId == parent.Id);
        child.IntervalWeeks.Should().Be(parent.IntervalWeeks).And.Be(2);

        var rangeEnd = Today.AddDays(20);
        var parentDates = HabitScheduleService.GetScheduledDates(parent, Today, rangeEnd, weekStartDay: 1);
        var childDates = HabitScheduleService.GetScheduledDates(child, Today, rangeEnd, weekStartDay: 1);
        childDates.Should().Equal(parentDates);
        childDates.Should().NotContain(Today.AddDays(3));
    }

    [Fact]
    public async Task WithInlineSubHabits_TakeTheBadHabitMarkAndTheWeekdaysOfTheParentUnlessTheyGiveTheirOwn()
    {
        var addedHabits = new List<Habit>();
        await _habitRepo.AddAsync(Arg.Do<Habit>(addedHabits.Add), Arg.Any<CancellationToken>());

        var result = await Execute("""
        {
            "title": "Junk food", "is_bad_habit": true,
            "frequency_unit": "Day", "frequency_quantity": 1, "days": ["Monday", "Friday"],
            "sub_habits": [
                {"title": "Soda"},
                {"title": "Fruit", "is_bad_habit": false, "frequency_unit": "Day", "frequency_quantity": 1, "days": ["Tuesday"]},
                {"title": "No sugar"}
            ]
        }
        """);

        result.Success.Should().BeTrue(result.Error);
        var soda = addedHabits.Single(habit => habit.Title == "Soda");
        soda.IsBadHabit.Should().BeTrue();
        soda.Days.Should().Equal(DayOfWeek.Monday, DayOfWeek.Friday);
        var fruit = addedHabits.Single(habit => habit.Title == "Fruit");
        fruit.IsBadHabit.Should().BeFalse();
        fruit.Days.Should().Equal(DayOfWeek.Tuesday);
        addedHabits.Single(habit => habit.Title == "No sugar").IsBadHabit.Should().BeFalse();
    }

    [Fact]
    public async Task WithInlineSubHabitExplicitCadence_DoesNotInheritParentInterval()
    {
        var addedHabits = new List<Habit>();
        _habitRepo.AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                addedHabits.Add(call.Arg<Habit>());
                return Task.CompletedTask;
            });

        var result = await Execute("""
        {
            "title": "Alternating routine",
            "frequency_unit": "Day",
            "frequency_quantity": 1,
            "interval_weeks": 2,
            "days": ["Monday"],
            "sub_habits": [
                {
                    "title": "Weekly Child",
                    "frequency_unit": "Week",
                    "frequency_quantity": 1
                }
            ]
        }
        """);

        result.Success.Should().BeTrue();
        var child = addedHabits.Single(habit => habit.ParentHabitId is not null);
        child.FrequencyUnit.Should().Be(FrequencyUnit.Week);
        child.FrequencyQuantity.Should().Be(1);
        child.Days.Should().BeEmpty();
        child.IntervalWeeks.Should().BeNull();
    }

    [Fact]
    public async Task WithInlineSubHabitIntervalOverride_UsesExplicitInterval()
    {
        var addedHabits = new List<Habit>();
        _habitRepo.AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                addedHabits.Add(call.Arg<Habit>());
                return Task.CompletedTask;
            });

        var result = await Execute("""
        {
            "title": "Alternating routine",
            "frequency_unit": "Day",
            "frequency_quantity": 1,
            "interval_weeks": 2,
            "sub_habits": [
                {
                    "title": "Weekly Child",
                    "frequency_unit": "Week",
                    "frequency_quantity": 1,
                    "interval_weeks": 1
                }
            ]
        }
        """);

        result.Success.Should().BeTrue();
        addedHabits.Single(habit => habit.ParentHabitId is not null)
            .IntervalWeeks.Should().Be(1);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("OneTime", false)]
    public async Task HabitRecurrence_ExplicitOneTimeCreatesWhileNullRequestsClarification(string? frequency, bool clarifies)
    {
        var result = await Execute(JsonSerializer.Serialize(new { title = "Exercise habit", frequency_unit = frequency }));
        result.Success.Should().BeTrue(result.Error);
        if (clarifies)
        {
            result.Payload.Should().NotBeNull();
            await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
        }
        else
        {
            result.EntityId.Should().NotBeNull();
            await _habitRepo.Received(1).AddAsync(Arg.Is<Habit>(habit => habit.FrequencyUnit == null), Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData("InvalidUnit")]
    [InlineData("99")]
    [InlineData("0")]
    public async Task InvalidFrequencyUnit_ReturnsCorrectableToolError(string value)
    {
        var result = await Execute(JsonSerializer.Serialize(new { title = "Task", frequency_unit = value }));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("frequency_unit");
    }

    [Fact]
    public async Task WithExistingTags_ReusesExistingTags()
    {
        var existingTag = Tag.Create(UserId, "Health", "#ff0000").Value;
        _tagRepo.FindTrackedAsync(
            Arg.Any<Expression<Func<Tag, bool>>>(),
            Arg.Any<CancellationToken>()
        ).Returns(new List<Tag> { existingTag }.AsReadOnly());

        var result = await Execute("""{"title": "Run", "tag_names": ["Health"]}""");

        result.Success.Should().BeTrue();
        await _tagRepo.DidNotReceive().AddAsync(Arg.Any<Tag>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithSubHabits_CreatesParentAndChildren()
    {
        var result = await Execute("""
        {
            "title": "Before Bed",
            "frequency_unit": "Day",
            "sub_habits": [
                {"title": "Brush teeth"},
                {"title": "Floss"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        await _habitRepo.Received(3).AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HabitLimitFailsWithoutEntitlementCode()
    {
        _payGate.CanCreateHabits(UserId, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure("Habit limit reached."));

        var result = await Execute("""{"title": "New Workout"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("Habit limit reached");
        result.ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task WithDueTimeAndScheduledReminders_PreservesClockTimeInRelativeStore()
    {
        var result = await Execute("""
        {
            "title": "Standup",
            "due_time": "08:00",
            "reminder_enabled": true,
            "scheduled_reminders": [
                {"when": "same_day", "time": "07:30"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(habit =>
                habit.Title == "Standup"
                && habit.RelativeReminders.Any(r => r.When == ScheduledReminderWhen.SameDay && r.Time == new TimeOnly(7, 30))
                && habit.ScheduledReminders.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithDueTimeAndDayBeforeScheduledReminder_PreservesClockTime()
    {
        var result = await Execute("""
        {
            "title": "Standup",
            "due_time": "08:00",
            "reminder_enabled": true,
            "scheduled_reminders": [
                {"when": "day_before", "time": "20:00"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(habit =>
                habit.Title == "Standup"
                && habit.RelativeReminders.Any(r => r.When == ScheduledReminderWhen.DayBefore && r.Time == new TimeOnly(20, 0))
                && habit.ScheduledReminders.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithoutDueTime_KeepsScheduledReminderStore()
    {
        var result = await Execute("""
        {
            "title": "Appointment",
            "reminder_enabled": true,
            "scheduled_reminders": [
                {"when": "same_day", "time": "09:00"},
                {"when": "day_before", "time": "20:00"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(habit =>
                habit.Title == "Appointment"
                && habit.ScheduledReminders.Count == 2),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithMultipleTagsAndGoals_CreatesAndAssignsAll()
    {
        _tagRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Tag, bool>>>(),
            Arg.Any<Func<IQueryable<Tag>, IQueryable<Tag>>?>(),
            Arg.Any<CancellationToken>()
        ).Returns((Tag?)null);

        var goal1 = Goal.Create(UserId, "Goal A", 1, "goal").Value;
        var goal2 = Goal.Create(UserId, "Goal B", 1, "goal").Value;
        _goalRepo.FindTrackedAsync(
            Arg.Any<Expression<Func<Goal, bool>>>(),
            Arg.Any<CancellationToken>()
        ).Returns(new List<Goal> { goal1, goal2 });

        var result = await Execute($$$"""
        {
            "title": "Full Workout",
            "tag_names": ["Health", "Fitness", "Morning"],
            "goal_ids": ["{{{goal1.Id}}}", "{{{goal2.Id}}}"]
        }
        """);

        result.Success.Should().BeTrue();
        await _tagRepo.Received(3).AddAsync(Arg.Any<Tag>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithSubHabitsWithEmoji_CreatesParentAndChildrenWithEmoji()
    {
        var result = await Execute("""
        {
            "title": "Workout",
            "frequency_unit": "Day",
            "emoji": "🏋️",
            "sub_habits": [
                {"title": "Push-ups", "emoji": "💪"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(habit => habit.Title == "Workout" && habit.Emoji == "🏋️"),
            Arg.Any<CancellationToken>());
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(habit => habit.Title == "Push-ups" && habit.Emoji == "💪"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithDuplicateTagNames_DeduplicatesTags()
    {
        _tagRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Tag, bool>>>(),
            Arg.Any<Func<IQueryable<Tag>, IQueryable<Tag>>?>(),
            Arg.Any<CancellationToken>()
        ).Returns((Tag?)null);

        var result = await Execute("""{"title": "Run", "tag_names": ["Health", "health", "HEALTH"]}""");

        result.Success.Should().BeTrue();
        await _tagRepo.Received(1).AddAsync(Arg.Any<Tag>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithEmptyTagNames_FiltersThem()
    {
        var result = await Execute("""{"title": "Run", "tag_names": ["", "  ", "Valid"]}""");

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task WithEmptyGoalIds_SkipsGoalLinking()
    {
        var result = await Execute("""{"title": "Run", "goal_ids": []}""");

        result.Success.Should().BeTrue();
        await _goalRepo.DidNotReceive().FindTrackedAsync(
            Arg.Any<Expression<Func<Goal, bool>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithInvalidGoalIds_RejectsBeforeWriting()
    {
        var result = await Execute("""{"title": "Run", "goal_ids": ["not-a-guid"]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("goal_ids");
        await _habitRepo.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubHabitWithDueDate_UsesSubDueDate()
    {
        var result = await Execute("""
        {
            "title": "Project",
            "frequency_unit": "Day",
            "frequency_quantity": 1,
            "days": ["Wednesday"],
            "sub_habits": [
                {"title": "Phase 1", "due_date": "2026-06-01"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        var habits = AddedHabits();
        habits.Should().HaveCount(2);
        var parent = habits.Single(habit => habit.ParentHabitId is null);
        parent.Days.Should().Equal(DayOfWeek.Wednesday);
        var child = habits.Single(habit => habit.ParentHabitId == parent.Id);
        child.NextDueDate.Should().Be(new DateOnly(2026, 6, 1));
        child.Schedule.Should().Be(HabitSchedule.Recurring);
        child.FrequencyUnit.Should().Be(parent.FrequencyUnit).And.Be(FrequencyUnit.Day);
        child.FrequencyQuantity.Should().Be(parent.FrequencyQuantity).And.Be(1);
        child.Days.Should().BeEmpty();
    }

    [Fact]
    public async Task FullHabitWithAllOptions_CreatesSuccessfully()
    {
        _tagRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Tag, bool>>>(),
            Arg.Any<Func<IQueryable<Tag>, IQueryable<Tag>>?>(),
            Arg.Any<CancellationToken>()
        ).Returns((Tag?)null);

        var result = await Execute("""
        {
            "title": "Complete Habit",
            "description": "A fully configured habit",
            "frequency_unit": "Day",
            "frequency_quantity": 1,
            "days": ["Monday", "Wednesday"],
            "due_date": "2026-04-10",
            "end_date": "2026-12-31",
            "due_time": "14:30",
            "is_bad_habit": false,
            "is_flexible": false,
            "reminder_enabled": true,
            "reminder_times": [10, 30],
            "tag_names": ["Productivity"],
            "checklist_items": [
                {"text": "Step 1"},
                {"text": "Step 2", "is_checked": true}
            ],
            "scheduled_reminders": [
                {"when": "same_day", "time": "08:00"}
            ]
        }
        """);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("Complete Habit");
        result.EntityId.Should().NotBeNullOrEmpty();
    }

    private async Task<ToolResult> Execute(string json)
    {
        var args = JsonDocument.Parse(json).RootElement;
        return await _tool.ExecuteAsync(args, UserId, CancellationToken.None);
    }
}
