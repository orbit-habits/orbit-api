using FluentAssertions;
using NSubstitute;
using Orbit.Application.Goals.Queries;
using Orbit.Application.Goals.Services;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using System.Linq.Expressions;
using Orbit.Application.Common;

namespace Orbit.Application.Tests.Queries.Goals;

public class GetGoalMetricsQueryHandlerTests
{
    private readonly IGenericRepository<Goal> _goalRepo = Substitute.For<IGenericRepository<Goal>>();
    private readonly IUserDateService _userDateService = Substitute.For<IUserDateService>();
    private readonly IGoalProgressReadSyncer _goalProgressReadSyncer = Substitute.For<IGoalProgressReadSyncer>();
    private readonly GetGoalMetricsQueryHandler _handler;

    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid GoalId = Guid.NewGuid();
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);

    public GetGoalMetricsQueryHandlerTests()
    {
        Orbit.Tests.Shared.RepositoryProjections.FromFind<Goal, GoalHabitLogRow>(_goalRepo, includes: true);
        _handler = new GetGoalMetricsQueryHandler(
            _goalRepo,
            _userDateService,
            _goalProgressReadSyncer);
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(Today);
        _goalProgressReadSyncer.ComputeFreshValuesForGoalsAsync(UserId, Today, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == GoalId), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int>());
    }

    private static Goal CreateTestGoal()
    {
        return Goal.Create(UserId, "Test Goal", 100, "pages").Value;
    }

    private void ArrangeGoal(Goal? goal)
    {
        _goalRepo.FindAsync(
            Arg.Any<Expression<Func<Goal, bool>>>(),
            Arg.Any<Func<IQueryable<Goal>, IQueryable<Goal>>?>(),
            Arg.Any<CancellationToken>())
            .Returns((goal is null ? new List<Goal>() : [goal]).AsReadOnly());
    }

    [Fact]
    public async Task Handle_GoalFound_ReturnsMetrics()
    {
        var goal = CreateTestGoal();
        ArrangeGoal(goal);

        var query = new GetGoalMetricsQuery(UserId, GoalId);

        var result = await _handler.Handle(query, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().NotBeNull();
        result.Value.ProgressPercentage.Should().Be(0);
    }

    [Fact]
    public async Task Handle_GoalNotFound_ReturnsFailure()
    {
        ArrangeGoal(null);

        var query = new GetGoalMetricsQuery(UserId, GoalId);

        var result = await _handler.Handle(query, CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ErrorMessages.GoalNotFound.Message);
        result.ErrorCode.Should().Be("GOAL_NOT_FOUND");
    }

    [Fact]
    public async Task Handle_CallsUserDateService()
    {
        var goal = CreateTestGoal();
        ArrangeGoal(goal);

        var query = new GetGoalMetricsQuery(UserId, GoalId);

        await _handler.Handle(query, CancellationToken.None);

        await _userDateService.Received(1).GetUserTodayAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_WithBadHabitLinkedStreakGoal_CalculatesMetricsFromFreshValueWithoutPersisting()
    {
        var goal = Goal.Create(new Goal.CreateGoalParams(
            UserId,
            "Avoid doom scrolling",
            7,
            "days",
            Type: GoalType.Streak)).Value;

        var badHabit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId,
            "Doom scrolling",
            FrequencyUnit.Day,
            1,
            IsBadHabit: true,
            DueDate: Today.AddDays(-1))).Value;

        badHabit.AddGoal(goal);
        goal.AddHabit(badHabit);
        ArrangeGoal(goal);
        _goalProgressReadSyncer.ComputeFreshValuesForGoalsAsync(UserId, Today, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == GoalId), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [goal.Id] = 2 });

        var result = await _handler.Handle(new GetGoalMetricsQuery(UserId, GoalId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.ProgressPercentage.Should().Be(Math.Round(2m / 7m * 100, 1));
        goal.Status.Should().Be(GoalStatus.Active);
    }

    [Fact]
    public async Task Handle_LinkedStandardGoal_CalculatesMetricsFromFreshValueWithoutCompleting()
    {
        var goal = Goal.Create(UserId, "Read books", 10, "books").Value;
        var habit = Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId,
            "Read",
            FrequencyUnit.Day,
            1,
            DueDate: Today)).Value;
        goal.AddHabit(habit);
        ArrangeGoal(goal);
        _goalProgressReadSyncer.ComputeFreshValuesForGoalsAsync(UserId, Today, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == GoalId), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int> { [goal.Id] = 3 });

        var result = await _handler.Handle(new GetGoalMetricsQuery(UserId, GoalId), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value.ProgressPercentage.Should().Be(30);
        goal.CurrentValue.Should().Be(3);
        goal.Status.Should().Be(GoalStatus.Active);
    }

    [Fact]
    public async Task Handle_GoalMadeInTheEvening_CountsItsDaysFromTheLocalDay()
    {
        var today = new DateOnly(2026, 3, 25);
        var goal = Goal.Create(UserId, "Read", 100, "pages").Value;
        typeof(Goal).GetProperty(nameof(Goal.CreatedAtUtc))!.SetValue(goal, new DateTime(2026, 3, 21, 1, 0, 0, DateTimeKind.Utc));
        goal.UpdateProgress(50).IsSuccess.Should().BeTrue();
        ArrangeGoal(goal);
        _userDateService.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(today);
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
        _goalProgressReadSyncer.ComputeFreshValuesForGoalsAsync(UserId, today, Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == GoalId), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, int>());

        var result = await _handler.Handle(new GetGoalMetricsQuery(UserId, GoalId), CancellationToken.None);

        result.Value.VelocityPerDay.Should().Be(10);
    }
}
