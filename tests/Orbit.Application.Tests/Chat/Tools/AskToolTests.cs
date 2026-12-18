using System.Linq.Expressions;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat.Tools;

public partial class AskToolTests : IDisposable
{
    private readonly ChatToolPipeline _pipeline;
    private readonly IGenericRepository<Habit> _habits = Substitute.For<IGenericRepository<Habit>>();
    private readonly IUserDateService _dates = Substitute.For<IUserDateService>();
    private readonly AskTool _tool;
    private static readonly Guid UserId = Guid.NewGuid();

    public AskToolTests()
    {
        var planner = new BulkHabitReplayPlanner(Substitute.For<IIdempotencyContext>(),
            Substitute.For<IIdempotencyStore>(), Substitute.For<IUnitOfWork>());
        _pipeline = new(services => services.AddSingleton(_habits).AddSingleton(_dates));
        _pipeline.Users.GetByIdAsync(UserId, Arg.Any<CancellationToken>()).Returns(_pipeline.User);
        var mediator = _pipeline.Mediator;
        _tool = new AskTool(new BulkCreateHabitsTool(mediator),
            new BulkLogHabitsTool(mediator, _habits, _dates, planner),
            new BulkSkipHabitsTool(mediator, _habits, _dates, planner), _dates);
        _dates.GetUserTodayAsync(UserId, Arg.Any<CancellationToken>()).Returns(new DateOnly(2026, 4, 3));
    }

    public void Dispose() => _pipeline.Dispose();

    [Fact]
    public void Description_OwnsSelectionGuidanceOutsideTheGlobalPrompt()
    {
        _tool.Description.Should().Contain("A single discrete selection always uses ask form choice with top-level question and options, including when the question also requests a free-text change. Reserve form question for multiple separate input fields.");
        _tool.Description.Should().Contain("Duplicate targets: A singular name matching duplicate titles remains unresolved even when the account index contains every matching ID. Call query_habits with search and for_selection=true, then ask with form choice; never pass all matching IDs to bulk_log_habits or any other bulk write.");
    }

    [Theory]
    [InlineData("title")]
    [InlineData("multiSelect")]
    [InlineData("allowFreeText")]
    [InlineData("action")]
    [InlineData("items")]
    public async Task OptionalNull_ChoiceBehavesLikeAbsent(string field)
    {
        var body = new Dictionary<string, object?>
        {
            ["form"] = "choice",
            ["question"] = "When?",
            ["options"] = new[] { new { id = "a", label = "Morning" }, new { id = "b", label = "Evening" } }
        };
        var absent = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(body), UserId, default);
        body[field] = null;
        var explicitNull = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(body), UserId, default);
        absent.Success.Should().BeTrue();
        explicitNull.Should().BeEquivalentTo(absent);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task Choice_EnforcesOptionCount(int count, bool valid)
    {
        var args = JsonSerializer.SerializeToElement(new
        {
            form = "choice",
            question = "When?",
            options = Enumerable.Range(0, count).Select(i => new { id = i.ToString(), label = "Option " + i })
        });
        (await _tool.ExecuteAsync(args, UserId, default)).Success.Should().Be(valid);
    }

    [Theory]
    [InlineData("question", 120, true)]
    [InlineData("question", 121, false)]
    [InlineData("label", 20, true)]
    [InlineData("label", 21, false)]
    [InlineData("label", 41, false)]
    [InlineData("description", 24, true)]
    [InlineData("description", 25, false)]
    [InlineData("description", 81, false)]
    public async Task Choice_EnforcesTextLimits(string field, int count, bool valid)
    {
        var args = JsonSerializer.SerializeToElement(new
        {
            form = "choice",
            question = field == "question" ? new string('q', count) : "When?",
            options = new[] { new { id = "a", label = field == "label" ? new string('l', count) : "Morning",
                description = field == "description" ? new string('d', count) : "Early" },
                new { id = "b", label = "Evening", description = "Later" } }
        });
        (await _tool.ExecuteAsync(args, UserId, default)).Success.Should().Be(valid);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(24, true)]
    [InlineData(25, false)]
    public async Task PickList_EnforcesDetailLimitWithoutCappingHabitLabel(int? count, bool valid)
    {
        var label = new string('l', 100);
        var detail = count.HasValue ? new string('d', count.Value) : null;
        var args = JsonSerializer.SerializeToElement(new
        {
            form = "pickList",
            title = "Choose",
            action = "create_habits",
            items = new[] { new { id = "a", label, detail, arguments = new { title = "Walk" } } }
        });

        var result = await _tool.ExecuteAsync(args, UserId, default);

        result.Success.Should().Be(valid);
        if (valid)
        {
            var item = result.Payload.Should().BeOfType<AiBlockDefinition>().Subject.Items.Should().ContainSingle().Subject;
            item.Label.Should().Be(label);
            item.Detail.Should().Be(detail);
        }
    }

    [Fact]
    public void Schema_DeclaresTextLimitsWithoutCappingPickListLabel()
    {
        var forms = JsonSerializer.SerializeToElement(_tool.GetParameterSchema()).GetProperty("properties")
            .GetProperty("input").GetProperty("anyOf");
        var option = forms[0].GetProperty("properties").GetProperty("options").GetProperty("items").GetProperty("properties");
        option.GetProperty("label").GetProperty("maxLength").GetInt32().Should().Be(20);
        option.GetProperty("description").GetProperty("maxLength").GetInt32().Should().Be(24);
        var item = forms[1].GetProperty("properties").GetProperty("items").GetProperty("items").GetProperty("properties");
        item.GetProperty("detail").GetProperty("maxLength").GetInt32().Should().Be(24);
        item.GetProperty("label").TryGetProperty("maxLength", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("{\"title\":\"Read\",\"due_time\":\"07:00\",\"reminder_enabled\":true,\"reminder_times\":[10],\"checklist_items\":[{\"text\":\"Choose a book\"}]}", true)]
    [InlineData("{\"title\":\"\"}", false)]
    [InlineData("{", false)]
    [InlineData("[]", false)]
    [InlineData("null", false)]
    public async Task PickList_ExpandsSparseJsonAndKeepsBulkValidation(string arguments, bool valid)
    {
        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            input = new
            {
                form = "pickList",
                title = "Choose",
                action = "create_habits",
                items = new[] { new { id = "draft", label = "Read", arguments } }
            }
        }), UserId, default);

        result.Success.Should().Be(valid, result.Error);
        if (!valid) return;
        var item = result.Payload.Should().BeOfType<AiBlockDefinition>().Subject.Items.Should().ContainSingle().Subject;
        var expanded = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments)!;
        foreach (var field in expanded)
            item.Arguments.GetProperty(field.Key).GetRawText().Should().Be(field.Value.GetRawText());
        item.Arguments.GetProperty("due_date").GetString().Should().Be("2026-04-03");
        await _habits.DidNotReceive().AddAsync(Arg.Any<Habit>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("create_habits", false)]
    [InlineData("log_habits", false)]
    [InlineData("skip_habits", false)]
    [InlineData("create_habits", true)]
    [InlineData("log_habits", true)]
    [InlineData("skip_habits", true)]
    public async Task PickList_ChecksEachItemAndCombinedArgumentsWithoutWriting(string action, bool includeIntro)
    {
        var habits = Enumerable.Range(0, 2).Select(i => Habit.Create(new HabitCreateParams(HabitSchedule.Recurring,
            UserId, "Habit " + i, FrequencyUnit.Day, 1, new DateOnly(2026, 4, 3))).Value).ToArray();
        _habits.FindAsync(Arg.Any<Expression<Func<Habit, bool>>>(), Arg.Any<Func<IQueryable<Habit>, IQueryable<Habit>>>(),
            Arg.Any<CancellationToken>()).Returns(call => habits.Where(call.Arg<Expression<Func<Habit, bool>>>().Compile()).ToList());
        var items = Enumerable.Range(0, 2).Select(i => new
        {
            id = i.ToString(),
            label = "Item " + i,
            arguments = action == "create_habits" ? JsonSerializer.SerializeToElement(new { title = "Habit " + i })
                : JsonSerializer.SerializeToElement(new { habit_id = habits[i].Id, date = "2026-04-03" })
        });
        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            form = "pickList",
            title = "Choose",
            action,
            items,
            intro = includeIntro ? "Choose habits to prepare a preview." : null
        }), UserId, default);
        result.Success.Should().BeTrue(result.Error);
        var definition = result.Payload.Should().BeOfType<AiBlockDefinition>().Subject;
        definition.Intro.Should().BeNull();
        definition.Items.Should().HaveCount(2);
        if (action == "create_habits")
            definition.Items.Should().OnlyContain(item => item.Arguments.GetProperty("due_date").GetString() == "2026-04-03");
        await _pipeline.UnitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PickList_RejectsItemsThatPassAloneButExceedTheBulkLimitTogether()
    {
        var stepCount = AppConstants.MaxBulkCreateNodes / (5 * AppConstants.MaxSubHabits);
        var items = Enumerable.Range(0, 5).Select(i => new
        {
            id = i.ToString(),
            label = "Item " + i,
            arguments = new { title = "Root " + i, sub_habits = Enumerable.Range(0, AppConstants.MaxSubHabits).Select(c => new { title = $"Child {i} {c}", sub_habits = Enumerable.Range(0, stepCount).Select(s => new { title = $"Step {i} {c} {s}" }).ToArray() }).ToArray() }
        }).ToArray();
        object PickList(object list) => new { form = "pickList", title = "Choose", action = "create_habits", items = list };
        foreach (var item in items)
            (await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(PickList(new[] { item })), UserId, default)).Success.Should().BeTrue();
        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(PickList(items)), UserId, default);
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ValidationErrorCodes.BulkCreateNodeLimit);
    }

    [Theory]
    [InlineData("create_habits", "{\"title\":\"\"}")]
    [InlineData("log_habits", "{\"habit_id\":\"bad\",\"date\":\"2026-04-03\"}")]
    [InlineData("skip_habits", "{\"habit_id\":\"bad\",\"date\":\"2026-04-03\"}")]
    public async Task PickList_RejectsArgumentsTheBulkToolRejects(string action, string arguments)
    {
        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            form = "pickList",
            title = "Choose",
            action,
            items = new[] { new { id = "a", label = "Bad", arguments = JsonDocument.Parse(arguments).RootElement } }
        }), UserId, default);
        result.Success.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public async Task PickList_EnforcesItemCount(int count, bool valid)
    {
        var items = Enumerable.Range(0, count).Select(i => new { id = i.ToString(), label = "Item", arguments = new { title = "Habit " + i } });
        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { form = "pickList", title = "Choose", action = "create_habits", items }), UserId, default);
        result.Success.Should().Be(valid);
    }

    [Fact]
    public async Task PickList_PropagatesBulkCommandValidationFailure()
    {
        var title = new string('a', AppConstants.MaxHabitTitleLength + 1);
        var result = await _tool.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            form = "pickList",
            title = "Choose",
            action = "create_habits",
            items = new[] { new { id = "a", label = "Long", arguments = new { title } } }
        }), UserId, default);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain(AppConstants.MaxHabitTitleLength.ToString());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"form\":\"choice\",\"question\":\"When?\",\"options\":[null,null]}")]
    public async Task MalformedArguments_FailWithoutThrowing(string json) =>
        (await _tool.ExecuteAsync(JsonDocument.Parse(json).RootElement, UserId, default)).Success.Should().BeFalse();

    [Fact]
    public void Metadata_DeclaresBothForms()
    {
        JsonSerializer.Serialize(_tool.GetParameterSchema()).Should().Contain("pickList").And.Contain("choice");
    }
}
