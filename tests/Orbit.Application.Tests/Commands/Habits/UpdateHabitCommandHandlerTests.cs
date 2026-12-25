using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.ValueObjects;
using System.Linq.Expressions;
using Orbit.Application.Common;

namespace Orbit.Application.Tests.Commands.Habits;

public class UpdateHabitCommandHandlerTests
{
    private readonly IGenericRepository<Habit> _habitRepo = Substitute.For<IGenericRepository<Habit>>();
    private readonly IGenericRepository<SentReminder> _sentReminderRepo = Substitute.For<IGenericRepository<SentReminder>>();
    private readonly IGenericRepository<Goal> _goalRepo = Substitute.For<IGenericRepository<Goal>>();
    private readonly IPayGateService _payGate = Substitute.For<IPayGateService>();
    private readonly IGoalCompletionService _goalCompletionService = Substitute.For<IGoalCompletionService>();
    private readonly IUserDateService _userDateService = Substitute.For<IUserDateService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly MemoryCache _cache = new MemoryCache(new MemoryCacheOptions());
    private readonly UpdateHabitCommandHandler _handler;

    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 3, 20);

    public UpdateHabitCommandHandlerTests()
    {
        Orbit.Tests.Shared.RepositoryProjections.HabitBranchReads(_habitRepo);
        _payGate.CanUseSlipAlerts(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result.Success()));
        _handler = new UpdateHabitCommandHandler(
            _habitRepo, _sentReminderRepo, _goalRepo, _payGate, _goalCompletionService,
            _userDateService, _unitOfWork, _cache, Substitute.For<IGenericRepository<Tag>>(), Substitute.For<IAppConfigService>());
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result>>>(0)(
                call.ArgAt<CancellationToken>(1)));

        _userDateService.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Today);
    }

    private static Habit CreateTestHabit(Guid? userId = null)
    {
        return Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            userId ?? UserId, "Original Title", FrequencyUnit.Day, 1,
            DueDate: Today)).Value;
    }

    private static Habit CreateCompletedRecurringHabit()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Completed recurring habit", FrequencyUnit.Day, 1,
            DueDate: Today, EndDate: Today)).Value;
        habit.Log(Today).IsSuccess.Should().BeTrue();
        habit.IsCompleted.Should().BeTrue();
        return habit;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(FrequencyUnit.Week, false)]
    [InlineData(null, true)]
    public async Task Handle_RepeatReminderAcceptsEverySchedule(FrequencyUnit? unit, bool general)
    {
        var habit = Habit.Create(new HabitCreateParams(general ? HabitSchedule.General
            : unit is null ? HabitSchedule.OneTime : HabitSchedule.Recurring,
            UserId, "Reminder", unit, unit is null ? null : 1, Today)).Value;
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit);
        var command = new UpdateHabitCommand(UserId, habit.Id, habit.Title, null, unit, unit is null ? null : 1,
            IsGeneral: general, Options: new(ReminderEnabled: true, RepeatReminder: new(480)));
        (await new Orbit.Application.Habits.Validators.UpdateHabitCommandValidator(_habitRepo).ValidateAsync(command)).IsValid.Should().BeTrue();
        (await _handler.Handle(command, default)).IsSuccess.Should().BeTrue();
        habit.RepeatIntervalMinutes.Should().Be(480);
    }

    private Habit LoggedMonthlyHabit()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Pagar contas",
            FrequencyUnit.Month, 1, new DateOnly(2027, 1, 10), MonthDays: [10])).Value;
        habit.Log(new DateOnly(2027, 1, 10)).IsSuccess.Should().BeTrue();
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit);
        _userDateService.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new DateOnly(2027, 1, 11));
        return habit;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_AddedMonthDayAfterACompletion_RecoversTheDayBeforeTheOldCursor(bool resendStartDate)
    {
        var habit = LoggedMonthlyHabit();
        var command = new UpdateHabitCommand(UserId, habit.Id, habit.Title, null, FrequencyUnit.Month, 1,
            StartDate: resendStartDate ? habit.StartDate : null, MonthDays: [10, 15]);

        (await new Orbit.Application.Habits.Validators.UpdateHabitCommandValidator(_habitRepo).ValidateAsync(command)).IsValid.Should().BeTrue();
        (await _handler.Handle(command, default)).IsSuccess.Should().BeTrue();

        habit.MonthDays.Should().Equal(10, 15);
        habit.NextDueDate.Should().Be(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public async Task Handle_PartialMonthDayUpdate_RecoversTheDayBeforeTheOldCursor()
    {
        var habit = LoggedMonthlyHabit();
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<string>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result<string>>>>(0)(call.ArgAt<CancellationToken>(1)));

        var result = await _handler.Handle(new UpdateHabitFieldsCommand(UserId, habit.Id,
            new BulkHabitChanges(HasMonthDays: true, MonthDays: [10, 15])), default);

        result.IsSuccess.Should().BeTrue();
        habit.NextDueDate.Should().Be(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public async Task Handle_UnchangedStartWithChangedInterval_UsesAccountCalendar()
    {
        var anchor = new DateOnly(2026, 10, 25);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Read", FrequencyUnit.Day, 1,
            anchor, Days: [DayOfWeek.Monday], StartDate: anchor)).Value;
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit);
        _userDateService.GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>()).Returns(1);

        var result = await _handler.Handle(new UpdateHabitCommand(UserId, habit.Id, "Read", null, FrequencyUnit.Day, 1,
            StartDate: anchor, IntervalWeeks: 2, Options: new(Days: [DayOfWeek.Monday])), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.NextDueDate.Should().Be(new DateOnly(2026, 11, 2));
        habit.ScheduledStartDate.Should().Be(anchor);
        await _userDateService.Received(1).GetUserTodayAsync(UserId, Arg.Any<CancellationToken>());
        await _userDateService.Received(1).GetUserWeekStartDayAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ExplicitStart_PassesAccountDayAndRetainsHistory()
    {
        var habit = CreateTestHabit();
        habit.Log(Today).IsSuccess.Should().BeTrue();
        _habitRepo.FindOneTrackedAsync(Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(), Arg.Any<CancellationToken>()).Returns(habit);
        var command = new UpdateHabitCommand(UserId, habit.Id, "Read", null, FrequencyUnit.Day, 1,
            StartDate: Today.AddDays(-1));
        (await _handler.Handle(command, CancellationToken.None)).IsSuccess.Should().BeTrue();
        habit.StartDate.Should().Be(Today.AddDays(-1));
        habit.NextDueDate.Should().Be(Today.AddDays(1));
        habit.Logs.Should().ContainSingle();
        (await _handler.Handle(command, CancellationToken.None)).IsSuccess.Should().BeTrue();
        habit.NextDueDate.Should().Be(Today.AddDays(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_EndDateReactivation_AllowanceRefused_LeavesHabitUnchanged(bool clearEndDate)
    {
        var habit = CreateCompletedRecurringHabit();
        var originalDueDate = habit.NextDueDate;
        var originalUpdatedAtUtc = habit.UpdatedAtUtc;
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        var refusal = Result.Failure("Reactivation refused.", ErrorCodes.HabitLimitReached);
        _payGate.CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>())
            .Returns(refusal);
        DateOnly? endDate = clearEndDate ? null : Today.AddDays(7);
        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated title", "Updated description", FrequencyUnit.Day, 1,
            ClearEndDate: clearEndDate,
            Options: new UpdateHabitCommandOptions(EndDate: endDate));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Should().BeSameAs(refusal);
        result.ErrorCode.Should().Be(ErrorCodes.HabitLimitReached);
        habit.IsCompleted.Should().BeTrue();
        habit.EndDate.Should().Be(Today);
        habit.NextDueDate.Should().Be(originalDueDate);
        habit.Title.Should().Be("Completed recurring habit");
        habit.Description.Should().BeNull();
        habit.UpdatedAtUtc.Should().Be(originalUpdatedAtUtc);
        await _payGate.Received(1).CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_EndDateReactivation_AllowanceGranted_UpdatesAndSaves(bool clearEndDate)
    {
        var habit = CreateCompletedRecurringHabit();
        var originalDueDate = habit.NextDueDate;
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _payGate.CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        DateOnly? endDate = clearEndDate ? null : Today.AddDays(7);
        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated title", "Updated description", FrequencyUnit.Day, 1,
            ClearEndDate: clearEndDate,
            Options: new UpdateHabitCommandOptions(EndDate: endDate));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.IsCompleted.Should().BeFalse();
        habit.EndDate.Should().Be(endDate);
        habit.NextDueDate.Should().Be(originalDueDate);
        habit.Title.Should().Be("Updated title");
        habit.Description.Should().Be("Updated description");
        await _payGate.Received(1).CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_TitleUpdateWithoutReactivation_DoesNotAskForAllowance()
    {
        var habit = CreateTestHabit();
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _payGate.CanCreateHabits(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure("Reactivation refused.", ErrorCodes.HabitLimitReached));
        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated title", habit.Description, FrequencyUnit.Day, 1);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.Title.Should().Be("Updated title");
        habit.IsCompleted.Should().BeFalse();
        habit.EndDate.Should().BeNull();
        await _payGate.DidNotReceive().CanCreateHabits(
            Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralReactivationAtCeiling_IsRefusedWithoutMutation()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Completed task", null, null, DueDate: Today)).Value;
        habit.Log(Today).IsSuccess.Should().BeTrue();
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _habitRepo.FindAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Habit>());
        _payGate.CanCreateHabits(UserId, 1, Arg.Any<CancellationToken>())
            .Returns(Result.Failure("You've reached the 1000 habit limit."));
        var command = new UpdateHabitCommand(
            UserId,
            habit.Id,
            habit.Title,
            habit.Description,
            habit.FrequencyUnit,
            habit.FrequencyQuantity,
            IsGeneral: true);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be("You've reached the 1000 habit limit.");
        habit.IsCompleted.Should().BeTrue();
        (habit.Schedule == HabitSchedule.General).Should().BeFalse();
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ValidCommand_UpdatesAndSaves()
    {
        var habit = CreateTestHabit();
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated Title", "New description",
            FrequencyUnit.Week, 1);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.Title.Should().Be("Updated Title");
        habit.Description.Should().Be("New description");
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, null, false)]
    [InlineData(true, null, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task Handle_SlipAlerts_OnlyEnablingRequiresPro(
        bool enabled, bool? requested, bool hasProAccess)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Original Title", FrequencyUnit.Day, 1, Today,
            SlipAlertEnabled: enabled)).Value;
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _payGate.CanUseSlipAlerts(UserId, Arg.Any<CancellationToken>())
            .Returns(hasProAccess ? Result.Success() : Result.PayGateFailure("Pro required"));
        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated Title", null, FrequencyUnit.Day, 1,
            Options: new UpdateHabitCommandOptions(SlipAlertEnabled: requested));
        var requiresPro = requested == true && !enabled;

        var result = await _handler.Handle(command, CancellationToken.None);

        if (requiresPro && !hasProAccess)
        {
            result.ErrorCode.Should().Be(Result.PayGateErrorCode);
            habit.Title.Should().Be("Original Title");
            habit.SlipAlertEnabled.Should().BeFalse();
            await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
        }
        else
        {
            result.IsSuccess.Should().BeTrue();
            habit.Title.Should().Be("Updated Title");
            habit.SlipAlertEnabled.Should().Be(requested ?? enabled);
            await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        }

        await _payGate.Received(requiresPro ? 1 : 0)
            .CanUseSlipAlerts(UserId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("unchanged", false)]
    [InlineData("reordered", false)]
    [InlineData("clock-equivalent", false)]
    [InlineData("offset-equivalent", false)]
    [InlineData("due-time", true)]
    [InlineData("clear-due-time", true)]
    [InlineData("enabled", true)]
    [InlineData("offsets", true)]
    [InlineData("relative", true)]
    [InlineData("clock", true)]
    public async Task Handle_ReminderSchedule_ClearsSentRowsOnlyWhenChanged(string change, bool clears)
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Timed habit", FrequencyUnit.Day, 1, Today,
            DueTime: new TimeOnly(9, 0), ReminderEnabled: true,
            ReminderTimes: [15, 30],
            RelativeReminders: [new(MinutesBefore: 60),
                new(When: ScheduledReminderWhen.SameDay, Time: new TimeOnly(8, 0))])).Value;
        var sent = SentReminder.Create(habit.Id, Today, 15);
        var yesterday = SentReminder.Create(habit.Id, Today.AddDays(-1), 15);
        var otherHabit = SentReminder.Create(Guid.NewGuid(), Today, 15);
        SentReminder[] rows = [sent, yesterday, otherHabit];
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _sentReminderRepo.FindAsync(
                Arg.Any<Expression<Func<SentReminder, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call => rows.Where(call.ArgAt<Expression<Func<SentReminder, bool>>>(0).Compile()).ToList());
        var options = new UpdateHabitCommandOptions(
            DueTime: habit.DueTime, ReminderEnabled: habit.ReminderEnabled,
            ReminderTimes: habit.ReminderTimes, RelativeReminders: habit.RelativeReminders);
        options = change switch
        {
            "reordered" => options with
            {
                ReminderTimes = [30, 15],
                RelativeReminders = habit.RelativeReminders.Reverse().ToList()
            },
            "clock-equivalent" => options with
            {
                RelativeReminders = null,
                ScheduledReminders = [new(ScheduledReminderWhen.SameDay, new TimeOnly(8, 0))]
            },
            "offset-equivalent" => options with
            {
                RelativeReminders = habit.RelativeReminders.Concat([new RelativeReminderTime(MinutesBefore: 15)]).ToList()
            },
            "due-time" => options with { DueTime = new TimeOnly(11, 0) },
            "clear-due-time" => options with { DueTime = null },
            "enabled" => options with { ReminderEnabled = false },
            "offsets" => options with { ReminderTimes = [10] },
            "relative" => options with { RelativeReminders = [new(MinutesBefore: 90)] },
            "clock" => options with
            {
                RelativeReminders = null,
                ScheduledReminders = [new(ScheduledReminderWhen.SameDay, new TimeOnly(7, 0))]
            },
            _ => options
        };
        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Renamed habit", null, FrequencyUnit.Day, 1, Options: options);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _sentReminderRepo.Received(clears ? 1 : 0).RemoveRange(Arg.Is<IEnumerable<SentReminder>>(rows => rows.Contains(sent)));
        _sentReminderRepo.DidNotReceive().RemoveRange(Arg.Is<IEnumerable<SentReminder>>(rows => rows.Contains(yesterday)));
        _sentReminderRepo.DidNotReceive().RemoveRange(Arg.Is<IEnumerable<SentReminder>>(rows => rows.Contains(otherHabit)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_UntimedReminderSchedule_ClearsSentRowsOnlyWhenChanged(bool changed)
    {
        var clock = new ScheduledReminderTime(ScheduledReminderWhen.SameDay, new TimeOnly(8, 0));
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Untimed habit", FrequencyUnit.Day, 1, Today,
            ReminderEnabled: true, ScheduledReminders: [clock])).Value;
        var sent = SentReminder.Create(habit.Id, Today, 0);
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _sentReminderRepo.FindAsync(
                Arg.Any<Expression<Func<SentReminder, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { sent });
        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Renamed habit", null, FrequencyUnit.Day, 1,
            Options: new UpdateHabitCommandOptions(
                ScheduledReminders: [changed ? clock with { Time = new TimeOnly(7, 0) } : clock]));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _sentReminderRepo.Received(changed ? 1 : 0).RemoveRange(Arg.Is<IEnumerable<SentReminder>>(rows => rows.Contains(sent)));
    }

    [Fact]
    public async Task Handle_TimedHabitScheduledReminderEdit_SavesFoldedClockReminder()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Timed habit", FrequencyUnit.Day, 1, Today,
            DueTime: new TimeOnly(9, 0),
            ScheduledReminders: [new(ScheduledReminderWhen.SameDay, new TimeOnly(8, 0))])).Value;
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(habit);
        _sentReminderRepo.FindAsync(
                Arg.Any<Expression<Func<SentReminder, bool>>>(),
                Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SentReminder>());
        var command = new UpdateHabitCommand(
            UserId, habit.Id, habit.Title, habit.Description, habit.FrequencyUnit, habit.FrequencyQuantity,
            Options: new UpdateHabitCommandOptions(
                DueTime: habit.DueTime,
                ScheduledReminders: [new(ScheduledReminderWhen.SameDay, new TimeOnly(10, 0))]));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.ScheduledReminders.Should().BeEmpty();
        habit.RelativeReminders.Should().ContainSingle().Which.Should().Be(
            new RelativeReminderTime(When: ScheduledReminderWhen.SameDay, Time: new TimeOnly(10, 0)));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithIntervalWeeks_UpdatesInterval()
    {
        var habit = CreateTestHabit();
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var command = new UpdateHabitCommand(
            UserId,
            habit.Id,
            habit.Title,
            habit.Description,
            habit.FrequencyUnit,
            habit.FrequencyQuantity,
            IntervalWeeks: 3);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.IntervalWeeks.Should().Be(3);
    }

    [Fact]
    public async Task Handle_LegacyPayloadWithoutIntervalWeeks_PreservesInterval()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId,
            "Alternating week habit",
            FrequencyUnit.Day,
            1,
            DueDate: Today,
            IntervalWeeks: 2)).Value;
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var command = new UpdateHabitCommand(
            UserId,
            habit.Id,
            "Updated title",
            habit.Description,
            habit.FrequencyUnit,
            habit.FrequencyQuantity);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.IntervalWeeks.Should().Be(2);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Handle_EveryTwoWeeksBecomesMonthlyWithNoInterval_IsDueEveryMonth(bool fieldsOnly, bool chosenDays)
    {
        var start = new DateOnly(2027, 1, 15);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Alternating week habit",
            FrequencyUnit.Day, 1, DueDate: start, Days: [start.DayOfWeek], IntervalWeeks: 2)).Value;
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<string>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result<string>>>>(0)(call.ArgAt<CancellationToken>(1)));
        IReadOnlyList<int>? monthDays = chosenDays ? [1, 15] : null;

        Result result = fieldsOnly
            ? await _handler.Handle(new UpdateHabitFieldsCommand(UserId, habit.Id, new BulkHabitChanges(
                HasFrequencyUnit: true, FrequencyUnit: FrequencyUnit.Month, HasDays: true, Days: [],
                HasMonthDays: chosenDays, MonthDays: monthDays)), CancellationToken.None)
            : await _handler.Handle(new UpdateHabitCommand(UserId, habit.Id, habit.Title, habit.Description,
                FrequencyUnit.Month, 1, DueDate: habit.NextDueDate, MonthDays: monthDays), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        var from = habit.NextDueDate;
        Enumerable.Range(0, 12).Select(month => new DateOnly(from.Year, from.Month, 15).AddMonths(month))
            .Where(date => date >= from)
            .Should().OnlyContain(date => HabitScheduleService.IsHabitDueOnDate(habit, date, 1));
    }

    /// <summary>
    /// The phone app from before the redesign sends the stored interval with each edit, also when only the unit changed:
    /// https://github.com/thomasluizon/orbit-ui-mobile/blob/b2b0a7ffcd/packages/shared/src/utils/habit-request-builders.ts#L155
    /// </summary>
    [Theory]
    [InlineData(FrequencyUnit.Month, false)]
    [InlineData(FrequencyUnit.Month, true)]
    [InlineData(FrequencyUnit.Year, false)]
    public async Task Handle_OldAppSendsTheStoredIntervalWithANewUnit_IsDueEachTime(FrequencyUnit unit, bool chosenDays)
    {
        var start = new DateOnly(2027, 1, 15);
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Alternating week habit",
            FrequencyUnit.Day, 1, DueDate: start, Days: [start.DayOfWeek], IntervalWeeks: 2)).Value;
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var result = await _handler.Handle(new UpdateHabitCommand(UserId, habit.Id, habit.Title, habit.Description,
            unit, 1, DueDate: habit.NextDueDate, IntervalWeeks: 2, MonthDays: chosenDays ? [1, 15] : null), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        var from = habit.NextDueDate;
        var months = unit == FrequencyUnit.Year ? 12 : 1;
        Enumerable.Range(0, 12).Select(turn => from.AddMonths(turn * months))
            .Where(date => !chosenDays || date.Day is 1 or 15)
            .Should().OnlyContain(date => HabitScheduleService.IsHabitDueOnDate(habit, date, 1));
    }

    [Fact]
    public async Task Handle_StoredIntervalWithTheSameUnit_KeepsTheInterval()
    {
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Alternating week habit",
            FrequencyUnit.Day, 1, DueDate: Today, IntervalWeeks: 2)).Value;
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var result = await _handler.Handle(new UpdateHabitCommand(UserId, habit.Id, "New title", habit.Description,
            habit.FrequencyUnit, habit.FrequencyQuantity, IntervalWeeks: 2), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        habit.IntervalWeeks.Should().Be(2);
    }

    [Fact]
    public async Task Handle_HabitNotFound_ReturnsFailure()
    {
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns((Habit?)null);

        var command = new UpdateHabitCommand(
            UserId, Guid.NewGuid(), "Title", null, FrequencyUnit.Day, 1);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WrongUser_ReturnsFailure()
    {
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns((Habit?)null);

        var command = new UpdateHabitCommand(
            Guid.NewGuid(), Guid.NewGuid(), "Title", null, FrequencyUnit.Day, 1);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
    }

    [Fact]
    public async Task Handle_InvalidTitle_ReturnsFailure()
    {
        var habit = CreateTestHabit();
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "", null, FrequencyUnit.Day, 1);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("Title");
    }

    [Fact]
    public async Task Handle_DueTimeChanged_ClearsSentReminder()
    {
        var habit = CreateTestHabit();
        var reminder = SentReminder.Create(habit.Id, Today, 15);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        _sentReminderRepo.FindAsync(
            Arg.Any<Expression<Func<SentReminder, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<SentReminder> { reminder }.AsReadOnly());

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            Options: new UpdateHabitCommandOptions(DueTime: new TimeOnly(14, 30)));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        _sentReminderRepo.Received(1).RemoveRange(Arg.Is<IEnumerable<SentReminder>>(rows => rows.Contains(reminder)));
    }

    [Fact]
    public async Task Handle_InvalidatesSummaryCache()
    {
        var habit = CreateTestHabit();
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var cacheKey = $"summary:{UserId}:{Today:yyyy-MM-dd}:en";
        _cache.Set(cacheKey, "cached-summary");

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1);

        await _handler.Handle(command, CancellationToken.None);

        _cache.TryGetValue(cacheKey, out _).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_ForeignGoalId_ReturnsFailureWithoutSaving()
    {
        var habit = CreateTestHabit();
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);
        _goalRepo.FindTrackedAsync(
            Arg.Any<Expression<Func<Goal, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<Goal>());

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            GoalIds: new List<Guid> { Guid.NewGuid() });

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorCodes.GoalNotFound);
        habit.Title.Should().Be("Original Title");
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_EmptyGoalIds_ClearsLinksAndSaves()
    {
        var habit = CreateTestHabit();
        var existingGoal = Goal.Create(UserId, "Existing", 10, "km").Value;
        habit.AddGoal(existingGoal);
        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            GoalIds: new List<Guid>());

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        habit.Goals.Should().BeEmpty();
        await _goalCompletionService.Received(1).SyncDerivedGoalsAsync(
            UserId, Arg.Any<IReadOnlyCollection<Guid>>(), Today, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralMatchesParent_Succeeds()
    {
        var parent = CreateTestHabit();
        var habit = CreateTestHabit();
        habit.SetParentHabitId(parent.Id);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit, parent);

        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns([parent]);

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            IsGeneral: (parent.Schedule == HabitSchedule.General));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        (habit.Schedule == HabitSchedule.General).Should().Be((parent.Schedule == HabitSchedule.General));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralMismatchesParent_ReturnsFailureWithoutSaving()
    {
        var parent = CreateTestHabit();
        var habit = CreateTestHabit();
        habit.SetParentHabitId(parent.Id);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit, parent);

        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns([parent]);

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            IsGeneral: !(parent.Schedule == HabitSchedule.General));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorCodes.GeneralMismatchWithParent);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralMatchesAllChildren_Succeeds()
    {
        var habit = CreateTestHabit();
        var child = CreateTestHabit();
        child.SetParentHabitId(habit.Id);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<Habit> { child }.AsReadOnly());

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            IsGeneral: (child.Schedule == HabitSchedule.General));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        (habit.Schedule == HabitSchedule.General).Should().Be((child.Schedule == HabitSchedule.General));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralMismatchesChild_ReturnsFailureWithoutSaving()
    {
        var habit = CreateTestHabit();
        var child = CreateTestHabit();
        child.SetParentHabitId(habit.Id);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<Habit> { child }.AsReadOnly());

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            IsGeneral: !(child.Schedule == HabitSchedule.General));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorCodes.GeneralMismatchWithChildren);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralMismatchesCompletedOneTimeTaskChild_Succeeds()
    {
        var habit = CreateTestHabit();
        var completedChild = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Completed one-time child", null, null, DueDate: Today)).Value;
        completedChild.SetParentHabitId(habit.Id);
        completedChild.Log(Today);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<Habit> { completedChild }.AsReadOnly());

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, null, null,
            IsGeneral: !(completedChild.Schedule == HabitSchedule.General));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        (habit.Schedule == HabitSchedule.General).Should().Be(!(completedChild.Schedule == HabitSchedule.General));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_IsGeneralMismatchesIncompleteOneTimeTaskChild_ReturnsFailureWithoutSaving()
    {
        var habit = CreateTestHabit();
        var incompleteChild = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Incomplete one-time child", null, null, DueDate: Today)).Value;
        incompleteChild.SetParentHabitId(habit.Id);

        _habitRepo.FindOneTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(habit);
        _habitRepo.FindAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(new List<Habit> { incompleteChild }.AsReadOnly());

        var command = new UpdateHabitCommand(
            UserId, habit.Id, "Updated", null, FrequencyUnit.Day, 1,
            IsGeneral: !(incompleteChild.Schedule == HabitSchedule.General));

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorCode.Should().Be(Orbit.Application.Common.ErrorCodes.GeneralMismatchWithChildren);
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_TitleEditOfADoneUndatedTask_KeepsItDone(bool fields)
    {
        var task = Habit.Create(new HabitCreateParams(HabitSchedule.General, UserId, "Buy a lamp", null, null, Today)).Value;
        task.Log(Today).IsSuccess.Should().BeTrue();
        _habitRepo.FindOneTrackedAsync(
                Arg.Any<Expression<Func<Habit, bool>>>(),
                Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
                Arg.Any<CancellationToken>())
            .Returns(task);
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Habit>());
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<string>>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task<Result<string>>>>(0)(call.ArgAt<CancellationToken>(1)));

        Result result = fields
            ? await _handler.Handle(new UpdateHabitFieldsCommand(UserId, task.Id,
                new BulkHabitChanges(HasTitle: true, Title: "Buy a desk lamp", HasIsGeneral: true, IsGeneral: true)), CancellationToken.None)
            : await _handler.Handle(new UpdateHabitCommand(UserId, task.Id, "Buy a desk lamp", null, null, null,
                IsGeneral: true), CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.Error);
        task.Title.Should().Be("Buy a desk lamp");
        task.IsCompleted.Should().BeTrue();
        await _payGate.DidNotReceive().CanCreateHabits(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
