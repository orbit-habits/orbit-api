using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class MoveHabitItemsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private Guid UserId => _pipeline.User.Id;

    public MoveHabitItemsToolTests() =>
        _pipeline.AppConfig.GetAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(100);

    public void Dispose() => _pipeline.Dispose();

    public static TheoryData<string> Forms() => ["move_habit_parent", "move_habit"];

    private static string ParentField(string form) => form == "move_habit" ? "new_parent_id" : "parent_id";

    private IAiTool Tool(string form) => form == "move_habit"
        ? new MoveHabitTool(_pipeline.Mediator, _pipeline.HabitRepository)
        : new MoveHabitParentTool(_pipeline.Mediator, _pipeline.HabitRepository);

    private List<Habit> AddHabits(int count)
    {
        var habits = Enumerable.Range(0, count).Select(index => HabitToolTestFactory.CreateHabit(UserId, $"Habit {index}")).ToList();
        _pipeline.Habits.AddRange(habits);
        return habits;
    }

    private static JsonElement Items(string form, IEnumerable<(Guid Habit, Guid? Parent)> items) =>
        JsonSerializer.SerializeToElement(new
        {
            items = items.Select(item => new Dictionary<string, string?>
            {
                ["habit_id"] = item.Habit.ToString(),
                [ParentField(form)] = item.Parent?.ToString()
            })
        });

    [Theory]
    [MemberData(nameof(Forms))]
    public void Schema_KeepsTheSingleArgumentsAndAddsItemsWithTheMaximum(string form)
    {
        var schema = JsonSerializer.SerializeToElement(Tool(form).GetParameterSchema());

        var properties = schema.GetProperty("properties");
        properties.TryGetProperty("habit_id", out _).Should().BeTrue();
        properties.TryGetProperty(ParentField(form), out _).Should().BeTrue();
        properties.GetProperty("items").GetProperty("maxItems").GetInt32().Should().Be(100);
        properties.GetProperty("items").GetProperty("items").GetProperty("properties")
            .TryGetProperty(ParentField(form), out _).Should().BeTrue();
        schema.GetProperty("required").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task EightyItemsUnderFourParents_RunOneCommandWithTheSameSavesAsTen(string form)
    {
        var parents = AddHabits(4);
        var habits = AddHabits(80);
        var items = habits.Select((habit, index) => (habit.Id, (Guid?)parents[index % 4].Id)).ToList();

        var result = await Tool(form).ExecuteAsync(Items(form, items), UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Moved 80 of 80");
        habits.Select((habit, index) => habit.ParentHabitId == parents[index % 4].Id).Should().AllBeEquivalentTo(true);
        await _pipeline.HabitRepository.Received(1).FindTrackedAsync(
            Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<CancellationToken>());
        await _pipeline.UnitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
        await _pipeline.Streaks.Received(1).RecalculateAsync(UserId, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TenItems_RunTheSameSavesAsEighty()
    {
        var parent = AddHabits(1)[0];
        var habits = AddHabits(10);

        var result = await Tool("move_habit_parent").ExecuteAsync(
            Items("move_habit_parent", habits.Select(habit => (habit.Id, (Guid?)parent.Id))), UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        await _pipeline.UnitOfWork.Received(2).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ParentLoop_IsAFailedItemAndTheOthersMove(string form)
    {
        var parent = AddHabits(1)[0];
        var child = HabitToolTestFactory.CreateHabit(UserId, "Child");
        child.SetParentHabitId(parent.Id);
        _pipeline.Habits.Add(child);
        var other = AddHabits(1)[0];

        var result = await Tool(form).ExecuteAsync(
            Items(form, [(parent.Id, child.Id), (other.Id, parent.Id)]), UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Moved 1 of 2");
        parent.ParentHabitId.Should().BeNull("a habit cannot move under its own child");
        other.ParentHabitId.Should().Be(parent.Id);
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("failed").GetArrayLength().Should().Be(1);
        var failed = payload.GetProperty("failed")[0];
        failed.GetProperty("habit_id").GetGuid().Should().Be(parent.Id);
        failed.GetProperty("error_code").GetString().Should().Be(ErrorCodes.CircularReference);
        failed.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ARejectedDepthMove_NeverLeavesALoopForALaterItem(string form)
    {
        _pipeline.AppConfig.GetAsync(AppConfigKeys.MaxHabitDepth, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(5);
        var chain = AddHabits(1);
        for (var level = 1; level < 4; level++)
        {
            var next = HabitToolTestFactory.CreateHabit(UserId, $"Level {level}");
            next.SetParentHabitId(chain[^1].Id);
            chain.Add(next);
            _pipeline.Habits.Add(next);
        }
        var a = AddHabits(1)[0];
        var b = HabitToolTestFactory.CreateHabit(UserId, "B");
        b.SetParentHabitId(a.Id);
        _pipeline.Habits.Add(b);

        var result = await Tool(form).ExecuteAsync(
            Items(form, [(b.Id, chain[^1].Id), (a.Id, b.Id)]), UserId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        result.Success.Should().BeTrue(result.Error);
        b.ParentHabitId.Should().Be(a.Id);
        a.ParentHabitId.Should().BeNull();
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").GetArrayLength().Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ARejectedPromotion_NeverSavesALoopForALaterItem(string form)
    {
        _pipeline.AppConfig.GetAsync(AppConfigKeys.FreeMaxHabits, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(1);
        var b = AddHabits(1)[0];
        AddHabits(1);
        var a = HabitToolTestFactory.CreateHabit(UserId, "A");
        a.SetParentHabitId(b.Id);
        _pipeline.Habits.Add(a);

        var result = await Tool(form).ExecuteAsync(
            Items(form, [(a.Id, null), (b.Id, a.Id)]), UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        a.ParentHabitId.Should().Be(b.Id);
        b.ParentHabitId.Should().BeNull("the move under its own child is refused once the promotion is");
        JsonSerializer.SerializeToElement(result.Payload).GetProperty("failed").GetArrayLength().Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ARepeatedHabitId_IsRefusedWholeAndWritesNothing(string form)
    {
        var parents = AddHabits(2);
        var habit = AddHabits(1)[0];

        var result = await Tool(form).ExecuteAsync(
            Items(form, [(habit.Id, parents[0].Id), (habit.Id, parents[1].Id)]), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain(habit.Id.ToString());
        habit.ParentHabitId.Should().BeNull();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task NullParent_PromotesTheHabitToTopLevel(string form)
    {
        var parent = AddHabits(1)[0];
        var nested = HabitToolTestFactory.CreateHabit(UserId, "Nested");
        nested.SetParentHabitId(parent.Id);
        _pipeline.Habits.Add(nested);

        var result = await Tool(form).ExecuteAsync(Items(form, [(nested.Id, null)]), UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        nested.ParentHabitId.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task OneUnknownHabitAmongTheItems_IsReportedAndTheOthersMove(string form)
    {
        var parent = AddHabits(1)[0];
        var habits = AddHabits(3);
        var items = habits.Select(habit => (habit.Id, (Guid?)parent.Id)).Append((Guid.NewGuid(), (Guid?)parent.Id));

        var result = await Tool(form).ExecuteAsync(Items(form, items), UserId, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.EntityName.Should().Contain("Moved 3 of 4");
        habits.Should().OnlyContain(habit => habit.ParentHabitId == parent.Id);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task OneHundredAndOneItems_AreRefusedWholeAndWriteNothing(string form)
    {
        var parent = AddHabits(1)[0];
        var habits = AddHabits(101);

        var result = await Tool(form).ExecuteAsync(
            Items(form, habits.Select(habit => (habit.Id, (Guid?)parent.Id))), UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("100");
        habits.Should().OnlyContain(habit => habit.ParentHabitId == null);
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ItemsWithTheSingleArguments_AreRefused(string form)
    {
        var habit = AddHabits(1)[0];
        var arguments = JsonSerializer.SerializeToElement(new
        {
            habit_id = habit.Id.ToString(),
            items = new[] { new Dictionary<string, string?> { ["habit_id"] = habit.Id.ToString() } }
        });

        var result = await Tool(form).ExecuteAsync(arguments, UserId, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("never both");
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Check_FailsForAHabitOrParentThatIsNotTheirs(string form)
    {
        var parent = AddHabits(1)[0];
        var habit = AddHabits(1)[0];
        var tool = (IArgumentCheckTool)Tool(form);

        var owned = await tool.CheckArgumentsAsync(Items(form, [(habit.Id, parent.Id)]), UserId, CancellationToken.None);
        var foreignParent = await tool.CheckArgumentsAsync(Items(form, [(habit.Id, Guid.NewGuid())]), UserId, CancellationToken.None);
        var foreignHabit = await tool.CheckArgumentsAsync(Items(form, [(Guid.NewGuid(), parent.Id)]), UserId, CancellationToken.None);

        owned.IsSuccess.Should().BeTrue();
        foreignParent.IsFailure.Should().BeTrue();
        foreignHabit.IsFailure.Should().BeTrue();
        habit.ParentHabitId.Should().BeNull("a check never writes");
    }
}
