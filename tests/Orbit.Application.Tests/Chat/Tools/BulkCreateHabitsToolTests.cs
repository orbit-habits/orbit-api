using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Application.Habits.Commands;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;

namespace Orbit.Application.Tests.Chat.Tools;

public sealed class BulkCreateHabitsToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline = new();
    private readonly BulkCreateHabitsTool _tool;

    private Guid UserId => _pipeline.User.Id;

    public BulkCreateHabitsToolTests() => _tool = new BulkCreateHabitsTool(_pipeline.Mediator);

    public void Dispose() => _pipeline.Dispose();

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData(42)]
    public async Task NestedMalformedParent_FailsWholeBatchBeforeAnyCommand(object parent)
    {
        var args = JsonSerializer.SerializeToElement(new
        {
            habits = new object[]
            {
                new { title = "Valid first" },
                new { title = "Parent", sub_habits = new[] { new { title = "Child", parent_habit_id = parent } } }
            }
        });
        var result = await _tool.ExecuteAsync(args, UserId, default);
        result.Success.Should().BeFalse();
        result.Error.Should().Be("parent_habit_id must contain a valid GUID.");
        _pipeline.Habits.Should().BeEmpty();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExplicitOneTime_IsAcceptedByTheBatchArgumentCheck()
    {
        var args = JsonSerializer.SerializeToElement(new
        {
            habits = new[] { new { title = "Exam", frequency_unit = "OneTime", due_date = "2026-10-30", due_time = "13:30" } }
        });
        (await _tool.CheckArgumentsAsync(args, UserId, default)).IsSuccess.Should().BeTrue();
        _pipeline.Habits.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Day", true)]
    [InlineData("OneTime", false)]
    public async Task ExistingParent_KeepsChildBoundsAndExplicitOneTime(string frequency, bool inherits)
    {
        var parent = CreateParent("Exam week");
        _pipeline.Habits.Add(parent);
        var args = JsonSerializer.SerializeToElement(new
        {
            parent_habit_id = parent.Id,
            habits = new[] { new { title = "Prepare", frequency_unit = frequency, due_date = "2026-10-27", end_date = frequency == "Day" ? "2026-10-30" : null } }
        });
        (await _tool.ExecuteAsync(args, UserId, default)).Success.Should().BeTrue();
        var child = _pipeline.Habits.Single(habit => habit.ParentHabitId == parent.Id);
        (child.FrequencyUnit is not null).Should().Be(inherits);
        child.EndDate.Should().Be(frequency == "Day" ? new DateOnly(2026, 10, 30) : null);
    }

    [Fact]
    public async Task PerItemParents_DispatchChildrenWithIndependentSchedules()
    {
        var roots = new[] { CreateParent("Morning"), CreateParent("Night") };
        _pipeline.Habits.AddRange(roots);
        var parents = new[] { roots[0].Id, roots[1].Id };
        var args = JsonSerializer.SerializeToElement(new
        {
            habits = new[]
            {
                new { title = "Take vitamin D", parent_habit_id = parents[0], frequency_unit = "Week", frequency_quantity = 1 },
                new { title = "Take rovustatina", parent_habit_id = parents[1], frequency_unit = "Day", frequency_quantity = 1 }
            }
        });

        (await _tool.ExecuteAsync(args, UserId, default)).Success.Should().BeTrue();

        var children = _pipeline.Habits.Where(habit => habit.ParentHabitId is not null).ToList();
        children.Select(habit => habit.ParentHabitId!.Value).Should().Equal(parents);
        children.Select(habit => habit.FrequencyUnit).Should().Equal(
            Orbit.Domain.Enums.FrequencyUnit.Week, Orbit.Domain.Enums.FrequencyUnit.Day);
        _pipeline.Habits.Where(habit => habit.ParentHabitId is null).Should().Equal(roots);
    }

    [Fact]
    public async Task NullParent_CreatesTheSameRootsAsAbsentParent()
    {
        (await Execute("""{"habits":[{"title":"Read"}]}""")).Success.Should().BeTrue();
        (await Execute("""{"parent_habit_id":null,"habits":[{"title":"Read"}]}""")).Success.Should().BeTrue();
        _pipeline.Habits.Should().HaveCount(2);
        _pipeline.Habits.Select(habit => (habit.Title, habit.ParentHabitId, habit.Schedule, habit.NextDueDate))
            .Distinct().Should().ContainSingle().Which.Title.Should().Be("Read");
    }

    [Theory]
    [MemberData(nameof(OptionalParameterCases.Fields), typeof(BulkCreateHabitsTool), "habits.items", MemberType = typeof(OptionalParameterCases))]
    public void OptionalNull_BulkItemHasSameDomainInputsAsAbsent(string field)
    {
        var absent = JsonSerializer.Deserialize<JsonElement>("""{"title":"Read"}""");
        var explicitNull = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["title"] = "Read", [field] = null });
        BulkCreateHabitsTool.ParseBulkHabitItem(explicitNull).Should()
            .BeEquivalentTo(BulkCreateHabitsTool.ParseBulkHabitItem(absent));
    }

    [Fact]
    public void Metadata_And_Schema_AreExposed()
    {
        _tool.Name.Should().Be("bulk_create_habits");
        _tool.Description.Should().NotBeNullOrWhiteSpace();
        _tool.GetParameterSchema().Should().NotBeNull();
    }

    [Fact]
    public async Task MissingHabits_ReturnsError()
    {
        var result = await Execute("{}");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habits is required");
    }

    [Fact]
    public async Task HabitsNotArray_ReturnsError()
    {
        var result = await Execute("""{"habits": "nope"}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("habits is required");
    }

    [Fact]
    public async Task HabitWithoutTitle_ReturnsError()
    {
        var result = await Execute("""{"habits": [{"description": "no title here"}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("non-empty title");
        _pipeline.Habits.Should().BeEmpty();
    }

    [Fact]
    public async Task EmptyArray_ReturnsNoHabitsError()
    {
        var result = await Execute("""{"habits": []}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("No habits provided");
    }

    [Fact]
    public async Task ValidHabitsWithSubHabits_ReportsSuccessCount()
    {
        var result = await Execute("""
            {"habits": [
              {"title": "Morning routine", "frequency_unit": "day", "frequency_quantity": 1, "interval_weeks": 2,
               "sub_habits": [{"title": "Make bed"}]},
              {"title": "Gym", "is_bad_habit": false, "end_date": "2026-05-10"}
            ]}
            """);

        result.Success.Should().BeTrue();
        result.EntityName.Should().Be("1/2 habits created");
        result.Payload.Should().BeOfType<BulkCreateResult>();
        var payload = JsonSerializer.SerializeToElement(result.Payload);
        payload.GetProperty("applied_count").GetInt32().Should().Be(1);
        payload.GetProperty("total_matched").GetInt32().Should().Be(2);
        payload.GetProperty("skipped_count").GetInt32().Should().Be(1);
        payload.GetProperty("partial").GetBoolean().Should().BeTrue();
        _pipeline.Habits.Should().HaveCount(2);
        var root = _pipeline.Habits.Single(habit => habit.ParentHabitId is null && habit.Title == "Morning routine");
        root.IntervalWeeks.Should().Be(2);
        _pipeline.Habits.Single(habit => habit.ParentHabitId == root.Id).Title.Should().Be("Make bed");
    }

    [Fact]
    public async Task InvalidNestedChild_RejectsWholeRequestBeforeWriting()
    {
        var result = await Execute("""{"habits":[{"title":"Morning routine","sub_habits":[{"description":"missing title"}]}]}""");
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("title");
        _pipeline.Habits.Should().BeEmpty();
    }

    [Fact]
    public async Task CommandFails_PropagatesError()
    {
        _pipeline.AppConfig.GetAsync(AppConfigKeys.FreeMaxHabits, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(0);

        var result = await Execute("""{"habits": [{"title": "Read"}]}""");

        result.Success.Should().BeFalse();
        result.Error.Should().Be(ErrorMessages.HabitLimitReached.Format(0).Message);
        _pipeline.Habits.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"title":"Read","frequency_unit":"day"}""", 1)]
    [InlineData("""{"title":"Read","frequency_unit":"week"}""", 1)]
    [InlineData("""{"title":"Read","frequency_unit":"day","frequency_quantity":3}""", 3)]
    [InlineData("""{"title":"Read","frequency_unit":"day","frequency_quantity":0}""", 0)]
    [InlineData("""{"title":"Read"}""", null)]
    public async Task FrequencyQuantity_DefaultsOnlyForRecurringItems(string itemJson, int? expected)
    {
        if (expected == 0)
        {
            await FluentActions.Invoking(() => Execute($"{{\"habits\":[{itemJson}]}}"))
                .Should().ThrowAsync<FluentValidation.ValidationException>();
            _pipeline.Habits.Should().BeEmpty();
            return;
        }

        (await Execute($"{{\"habits\":[{itemJson}]}}")).Success.Should().BeTrue();
        _pipeline.Habits.Should().ContainSingle().Which.FrequencyQuantity.Should().Be(expected);
    }

    [Fact]
    public async Task RecurringSubHabitWithoutQuantity_DefaultsToOne()
    {
        (await Execute("""{"habits":[{"title":"Routine","frequency_unit":"day","sub_habits":[{"title":"Read","frequency_unit":"week"}]}]}"""))
            .Success.Should().BeTrue();

        _pipeline.Habits.Single(habit => habit.ParentHabitId is not null).FrequencyQuantity.Should().Be(1);
    }

    [Fact]
    public void Schema_AdvertisesEverySupportedHabitDepth()
    {
        var schema = JsonSerializer.SerializeToElement(_tool.GetParameterSchema());
        var node = schema.GetProperty("properties").GetProperty("habits").GetProperty("items");
        for (var depth = 1; depth <= Orbit.Application.Common.AppConstants.MaxHabitDepth; depth++)
        {
            var fields = node.GetProperty("properties");
            fields.GetProperty("title").GetProperty("type").GetString().Should().Be("string");
            fields.TryGetProperty("sub_habits", out var children).Should().Be(depth < Orbit.Application.Common.AppConstants.MaxHabitDepth);
            if (depth < Orbit.Application.Common.AppConstants.MaxHabitDepth) node = children.GetProperty("items");
        }
    }

    [Fact]
    public async Task MonthDays_ReachTheBulkCreateCommand()
    {
        var result = await Execute("""
            {"habits": [{"title": "Pay bills", "frequency_unit": "Month", "frequency_quantity": 1, "month_days": [8, 15]}]}
            """);

        result.Success.Should().BeTrue();
        var item = _pipeline.Habits.Should().ContainSingle().Subject;
        item.MonthDays.Should().Equal(8, 15);
        item.FrequencyUnit.Should().Be(Orbit.Domain.Enums.FrequencyUnit.Month);
    }

    [Fact]
    public async Task OneRefusedLinkedHabit_RefusesTheWholeCallBeforeAnyWrite()
    {
        var result = await Execute($$"""
            {"habits": [
              {"title": "Morning routine", "frequency_unit": "day", "frequency_quantity": 1},
              {"title": "Gym", "frequency_unit": "day", "tag_ids": ["{{Guid.NewGuid()}}"]}
            ]}
            """);

        result.Success.Should().BeFalse();
        _pipeline.Habits.Should().BeEmpty();
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    private Habit CreateParent(string title) =>
        Habit.Create(new HabitCreateParams(HabitSchedule.Recurring, UserId, title, FrequencyUnit.Week, 1, new DateOnly(2026, 10, 26))).Value;

    private async Task<ToolResult> Execute(string json) =>
        await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, CancellationToken.None);
}
