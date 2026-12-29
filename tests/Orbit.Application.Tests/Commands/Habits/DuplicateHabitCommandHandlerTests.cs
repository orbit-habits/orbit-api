using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Orbit.Application.Common;
using Orbit.Application.Goals.Services;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using System.Linq.Expressions;

namespace Orbit.Application.Tests.Commands.Habits;

public class DuplicateHabitCommandHandlerTests
{
    private readonly IGenericRepository<Habit> _habitRepo = Substitute.For<IGenericRepository<Habit>>();
    private readonly IGenericRepository<HabitLog> _habitLogRepo = Substitute.For<IGenericRepository<HabitLog>>();
    private readonly IPayGateService _payGate = Substitute.For<IPayGateService>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly MemoryCache _cache = new MemoryCache(new MemoryCacheOptions());
    private readonly IUserDateService _userDateService = Substitute.For<IUserDateService>();
    private readonly IGoalCompletionService _goalCompletion = Substitute.For<IGoalCompletionService>();
    private readonly DuplicateHabitCommandHandler _handler;

    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 3, 20);

    public DuplicateHabitCommandHandlerTests()
    {
        Orbit.Tests.Shared.RepositoryProjections.HabitBranchReads(_habitRepo);
        _handler = new DuplicateHabitCommandHandler(_habitRepo, _habitLogRepo, _payGate, _unitOfWork, _userDateService, _goalCompletion, _cache);
        _userDateService.GetUserTodayAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Today);

        _payGate.CanCreateHabits(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _unitOfWork.ExecuteInTransactionAsync(
                Arg.Any<Func<CancellationToken, Task<Result<Guid>>>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var operation = call.ArgAt<Func<CancellationToken, Task<Result<Guid>>>>(0);
                return operation(call.ArgAt<CancellationToken>(1));
            });
    }

    [Fact]
    public async Task Handle_ValidHabit_DuplicatesSuccessfully()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Exercise", FrequencyUnit.Day, 1,
            Description: "Morning workout",
            DueDate: new DateOnly(2026, 3, 20))).Value;

        SetupAllHabitsForUser(new List<Habit> { original });

        var command = new DuplicateHabitCommand(UserId, original.Id);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBe(original.Id);
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(h => h.Title == "Exercise" && h.Id != original.Id),
            Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _unitOfWork.Received(1).AcquireAdvisoryLockAsync(
            HabitCeilingLock.ForUser(UserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_HabitNotFound_ReturnsFailure()
    {
        SetupAllHabitsForUser(new List<Habit>());

        var command = new DuplicateHabitCommand(UserId, Guid.NewGuid());

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ErrorMessages.HabitNotFound.Message);
        result.ErrorCode.Should().Be(ErrorCodes.HabitNotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handle_HabitLimitReached_ReturnsCodedFailure(bool isPtBr)
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Habit", FrequencyUnit.Day, 1, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;
        SetupAllHabitsForUser(new List<Habit> { original });

        _payGate.CanCreateHabits(Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.HabitLimitReached.Format(1000)));

        var command = new DuplicateHabitCommand(UserId, original.Id);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.ErrorArgs.Should().Equal(1000);
        ErrorCopy.TryResolve(result.ErrorCode, isPtBr, result.ErrorArgs, out var localized).Should().BeTrue();
        localized.Should().Be(isPtBr ? "Você chegou ao limite de 1000 hábitos." : "You've reached the 1000 habit limit.");
        result.ErrorCode.Should().Be(ErrorCodes.HabitLimitReached);
    }

    [Fact]
    public async Task Handle_DuplicatesAllProperties()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Complex Habit", FrequencyUnit.Day, 1,
            Description: "Daily check",
            Days: new List<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Friday },
            DueDate: new DateOnly(2026, 3, 20),
            DueTime: new TimeOnly(9, 0),
            DueEndTime: new TimeOnly(10, 0))).Value;

        SetupAllHabitsForUser(new List<Habit> { original });

        var command = new DuplicateHabitCommand(UserId, original.Id);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _habitRepo.Received(1).AddAsync(
            Arg.Is<Habit>(h =>
                h.Title == "Complex Habit" &&
                h.FrequencyUnit == FrequencyUnit.Day &&
                h.FrequencyQuantity == 1 &&
                h.Description == "Daily check"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithChildren_DuplicatesChildHabits()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Morning Routine", FrequencyUnit.Day, 1, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Brush teeth", FrequencyUnit.Day, 1,
            ParentHabitId: parent.Id, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;

        SetupAllHabitsForUser(new List<Habit> { parent, child });

        var command = new DuplicateHabitCommand(UserId, parent.Id);

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await _habitRepo.Received(2).AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_InvalidatesSummaryCache()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Habit", FrequencyUnit.Day, 1, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;
        SetupAllHabitsForUser(new List<Habit> { original });

        var cacheKey = $"summary:{UserId}:{Today:yyyy-MM-dd}:en";
        _cache.Set(cacheKey, "cached-summary");

        var command = new DuplicateHabitCommand(UserId, original.Id);

        await _handler.Handle(command, CancellationToken.None);

        _cache.TryGetValue(cacheKey, out _).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_CompletedOneTimeTask_PreservesCompletionOnDuplicate()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Buy hiking boots", null, null,
            DueDate: new DateOnly(2026, 6, 1))).Value;
        original.Log(new DateOnly(2026, 6, 2), "found them on sale").IsSuccess.Should().BeTrue();

        SetupAllHabitsForUser(new List<Habit> { original });
        SetupCompletionLogs(original.Logs);
        var added = CaptureAddedHabits();

        var result = await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var copy = added.Single();
        copy.Id.Should().NotBe(original.Id);
        copy.IsCompleted.Should().BeTrue();
        copy.Logs.Should().ContainSingle(l =>
            l.Date == new DateOnly(2026, 6, 2) && l.Note == "found them on sale" && l.Value > 0);
    }

    [Fact]
    public async Task Handle_CompletedOneTimeChild_PreservesCompletionOnDuplicatedChild()
    {
        var parent = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Plan trip", FrequencyUnit.Day, 1, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Book hotel", null, null,
            ParentHabitId: parent.Id, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;
        child.Log(new DateOnly(2026, 6, 3)).IsSuccess.Should().BeTrue();

        SetupAllHabitsForUser(new List<Habit> { parent, child });
        SetupCompletionLogs(child.Logs);
        var added = CaptureAddedHabits();

        var result = await _handler.Handle(new DuplicateHabitCommand(UserId, parent.Id), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        var childCopy = added.Single(h => h.Title == "Book hotel");
        childCopy.IsCompleted.Should().BeTrue();
        childCopy.Logs.Should().ContainSingle(l => l.Date == new DateOnly(2026, 6, 3));
        var parentCopy = added.Single(h => h.Title == "Plan trip");
        parentCopy.IsCompleted.Should().BeFalse();
        parentCopy.Logs.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_UncompletedOneTimeTask_StaysUncompleted()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime, UserId, "Renew passport", null, null, DueDate: DateOnly.FromDateTime(DateTime.UtcNow))).Value;

        SetupAllHabitsForUser(new List<Habit> { original });
        var added = CaptureAddedHabits();

        var result = await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        added.Single().IsCompleted.Should().BeFalse();
        added.Single().Logs.Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_RecurringHabitWithLogs_DoesNotCopyLogs()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Run", FrequencyUnit.Day, 1,
            DueDate: new DateOnly(2026, 6, 1))).Value;
        original.Log(new DateOnly(2026, 6, 1)).IsSuccess.Should().BeTrue();

        SetupAllHabitsForUser(new List<Habit> { original });
        var added = CaptureAddedHabits();

        var result = await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        added.Single().Logs.Should().BeEmpty();
        added.Single().IsCompleted.Should().BeFalse();
        await _habitLogRepo.DidNotReceive().FindAsync(
            Arg.Any<Expression<Func<HabitLog, bool>>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CompletionLogReadFilter_ExcludesLogsFromHabitsTheUserDoesNotOwn()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.OneTime,
            UserId, "Buy hiking boots", null, null,
            DueDate: new DateOnly(2026, 6, 1))).Value;
        original.Log(new DateOnly(2026, 6, 2)).IsSuccess.Should().BeTrue();
        SetupAllHabitsForUser(new List<Habit> { original });

        Expression<Func<HabitLog, bool>>? readFilter = null;
        _habitLogRepo.FindAsync(Arg.Any<Expression<Func<HabitLog, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                readFilter = call.Arg<Expression<Func<HabitLog, bool>>>();
                return (IReadOnlyList<HabitLog>)new List<HabitLog>();
            });

        await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None);

        readFilter.Should().NotBeNull();
        var matches = readFilter!.Compile();
        matches(HabitLog.Create(original.Id, new DateOnly(2026, 6, 2), 1)).Should().BeTrue("the user's own completion log is in scope");
        matches(HabitLog.Create(Guid.NewGuid(), new DateOnly(2026, 6, 2), 1)).Should().BeFalse("a completion log for a habit the user does not own must be excluded");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handle_TakesTheSwitchesAndTheGoalsOfTheHabitAndOfItsSubHabits(bool slipAlertsAllowed)
    {
        _payGate.CanUseSlipAlerts(UserId, Arg.Any<CancellationToken>())
            .Returns(slipAlertsAllowed ? Result.Success() : Result.PayGateFailure("Pro"));
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Smoking", FrequencyUnit.Day, 1, Today,
            IsBadHabit: true, ReminderEnabled: true, SlipAlertEnabled: true)).Value;
        var child = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Vaping", FrequencyUnit.Day, 1, Today,
            ParentHabitId: original.Id, IsBadHabit: true, ReminderEnabled: true, SlipAlertEnabled: true)).Value;
        var goal = Goal.Create(new Goal.CreateGoalParams(UserId, "Health", 10, "days")).Value;
        var childGoal = Goal.Create(new Goal.CreateGoalParams(UserId, "Lungs", 10, "days")).Value;
        original.AddGoal(goal);
        child.AddGoal(childGoal);
        SetupAllHabitsForUser([original, child]);
        var copies = CaptureAddedHabits();

        (await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();

        copies.Should().HaveCount(2).And.OnlyContain(copy => copy.ReminderEnabled && copy.SlipAlertEnabled == slipAlertsAllowed);
        copies.Single(copy => copy.Title == "Smoking").Goals.Should().Equal(goal);
        copies.Single(copy => copy.Title == "Vaping").Goals.Should().Equal(childGoal);
        await _goalCompletion.Received(1).SyncDerivedGoalsAsync(UserId,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && ids.Contains(goal.Id) && ids.Contains(childGoal.Id)),
            Today, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task Handle_EndedHabit_SaysSoInBothLanguagesAndMakesNoCopy(int endsIn, bool stillDue)
    {
        var end = Today.AddDays(endsIn);
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Antibiotic", FrequencyUnit.Day, 1,
            end, EndDate: end)).Value;
        if (!stillDue)
            original.Log(end).IsSuccess.Should().BeTrue();
        SetupAllHabitsForUser([original]);
        var copies = CaptureAddedHabits();

        var result = await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None);

        result.ErrorCode.Should().Be(ErrorCodes.HabitEnded);
        ErrorCopy.TryResolve(result.ErrorCode, false, result.ErrorArgs, out var english).Should().BeTrue();
        ErrorCopy.TryResolve(result.ErrorCode, true, result.ErrorArgs, out var portuguese).Should().BeTrue();
        english.Should().Be("This habit has ended. Change its end date, then copy it.");
        portuguese.Should().Be("Este hábito já terminou. Mude a data de término dele e faça a cópia depois.");
        copies.Should().BeEmpty();
    }

    private void SetupAllHabitsForUser(List<Habit> habits)
    {
        _habitRepo.FindTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(),
            Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>?>(),
            Arg.Any<CancellationToken>())
            .Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        _habitRepo.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>()).Returns(habits);
    }

    private void SetupCompletionLogs(IEnumerable<HabitLog> logs)
    {
        _habitLogRepo.FindAsync(
            Arg.Any<Expression<Func<HabitLog, bool>>>(),
            Arg.Any<CancellationToken>())
            .Returns(logs.ToList());
    }

    private List<Habit> CaptureAddedHabits()
    {
        var added = new List<Habit>();
        _habitRepo.AddAsync(Arg.Do<Habit>(added.Add), Arg.Any<CancellationToken>());
        return added;
    }

    [Fact]
    public async Task Handle_MonthlyHabitDueOnAClampedDay_CopiesItsOwnDay()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Pay the rent",
            FrequencyUnit.Month, 1, DueDate: new DateOnly(2026, 1, 31))).Value;
        original.Log(new DateOnly(2026, 1, 31)).IsSuccess.Should().BeTrue();
        SetupAllHabitsForUser([original]);
        Habit? copy = null;
        await _habitRepo.AddAsync(Arg.Do<Habit>(habit => copy = habit), Arg.Any<CancellationToken>());

        (await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();

        copy!.NextDueDate.Should().Be(new DateOnly(2026, 2, 28));
        copy.OriginalDayOfMonth.Should().Be(31);
        copy.Log(new DateOnly(2026, 2, 28)).IsSuccess.Should().BeTrue();
        copy.NextDueDate.Should().Be(new DateOnly(2026, 3, 31));
    }

    [Fact]
    public async Task Handle_SubHabits_KeepTheirOrder()
    {
        var original = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, "Morning",
            FrequencyUnit.Day, 1, DueDate: Today)).Value;
        Habit Child(string title, int position) => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title,
            FrequencyUnit.Day, 1, DueDate: Today, ParentHabitId: original.Id, Position: position)).Value;
        SetupAllHabitsForUser([original, Child("Third", 2), Child("First", 0), Child("Second", 1)]);
        var copies = new List<Habit>();
        await _habitRepo.AddAsync(Arg.Do<Habit>(copies.Add), Arg.Any<CancellationToken>());

        (await _handler.Handle(new DuplicateHabitCommand(UserId, original.Id), CancellationToken.None)).IsSuccess.Should().BeTrue();

        copies.Where(copy => copy.Title != "Morning").OrderBy(copy => copy.Position).Select(copy => copy.Title)
            .Should().Equal("First", "Second", "Third");
    }
}
