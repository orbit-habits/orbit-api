using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// Creates that lost the part of the day that the person said, in the must-pass run on api 84b98546c
/// (thomasluizon/orbit-tickets#2887). Each test replays the arguments of a failed attempt of that run.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("en", "add my vitamins.. each morning", "08:00", "08:00",
        new[] { "emoji", "due_time", "reminder_enabled", "reminder_times" })]
    [InlineData("en", "add: take the dog out each day, late in the afternoon", "17:00", "17:00",
        new[] { "frequency_unit", "frequency_quantity", "due_time", "reminder_enabled", "reminder_times", "emoji" })]
    [InlineData("en", "morning vitamins, every day", null, "08:00", new[] { "emoji" })]
    public async Task ChangeList_ACreateThatNamesAPartOfTheDayPreviewsThatTimeAsRequested(string language,
        string message, string? sentTime, string expectedTime, string[] suggested)
    {
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);
        var arguments = new
        {
            request_actions = new[] { "create" },
            habits = new[]
            {
                new
                {
                    suggested_fields = suggested,
                    title = "Take vitamins",
                    emoji = "💊",
                    frequency_unit = "Day",
                    frequency_quantity = 1,
                    due_time = sentTime,
                    reminder_enabled = sentTime is not null,
                    reminder_times = sentTime is null ? Array.Empty<int>() : [15]
                }
            }
        };

        var offers = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);

        var run = await RunChangeListAsync(language, _ => ChangeList(null, true, ("create", create.Name, arguments)),
            _ => [Text(language)], arrange: (store, _) => HoldWritesIn(store, offers, create, single), message: message, tools: [create, single]);

        var fields = run.Result.Value.PendingOperations.Should().ContainSingle().Subject
            .Items.Should().ContainSingle().Subject.Fields;
        var time = fields.Should().ContainSingle(field => field.Field == "due_time").Subject;
        time.NewValue.Should().Be(expectedTime);
        time.Provenance.Should().Be("requested");
        fields.Where(field => field.Field is "frequency_unit" or "frequency_quantity")
            .Should().HaveCount(2).And.OnlyContain(field => field.Provenance == "requested");
        fields.Single(field => field.Field == "emoji").Provenance.Should().Be("suggested");
    }

    [Theory]
    [InlineData("08:00", "take vitamins every morning")]
    [InlineData("08:00", "vitamins daily in the morning")]
    [InlineData("08:00", "add my vitamins.. each morning")]
    [InlineData("08:00", "i need to take vitamins first thing in the morning every day")]
    [InlineData("08:00", "morning vitamins, every day")]
    [InlineData("08:00", "tomar vitamina todo dia de manhã")]
    [InlineData("08:00", "vitaminas de manha, diario")]
    [InlineData("08:00", "cria habito vitamina .. toda manhã")]
    [InlineData("08:00", "todo dia cedo preciso tomar minhas vitaminas, anota")]
    [InlineData("08:00", "bota vitamina de manhãzinha todos os dias")]
    [InlineData("08:00", "adiciona vitamina pela manhã, diariamente")]
    [InlineData("17:00", "walk the dog every day late afternoon")]
    [InlineData("17:00", "daily dog walk.. end of the afternoon")]
    [InlineData("17:00", "add: take the dog out each day, late in the afternoon")]
    [InlineData("17:00", "every day around the end of the afternoon i walk my dog, track it")]
    [InlineData("17:00", "dog walk, late afternoons, daily")]
    [InlineData("17:00", "passear com o cachorro todo dia no final da tarde")]
    [InlineData("17:00", "cachorro .. todo dia .. fim de tarde")]
    [InlineData("17:00", "cria passeio do cachorro diario, no finzinho da tarde")]
    [InlineData("17:00", "todo dia no fim da tarde levo o cachorro pra andar, coloca ai")]
    [InlineData("17:00", "adiciona levar o cachorro, todos os dias, final da tarde")]
    [InlineData("17:00", "passear cachorro diariamente fim da tarde pf")]
    public void EveryMeasuredPhrasingKeepsItsTimeAndDailyFrequency(string time, string message)
    {
        var sent = TimedCreate($$"""
            {"due_time":"{{time}}","frequency_unit":"Day","frequency_quantity":1,
            "suggested_fields":["due_time","frequency_unit","frequency_quantity"]}
            """, message);
        var dropped = TimedCreate("""{"frequency_unit":"Day","suggested_fields":["due_time"]}""", message);

        sent.GetProperty("suggested_fields").GetArrayLength().Should().Be(0);
        dropped.GetProperty("suggested_fields").GetArrayLength().Should().Be(0);
        dropped.GetProperty("due_time").GetString().Should().Be(time);
    }

    [Theory]
    [InlineData("walk the dog every day")]
    [InlineData("walk the dog in the morning")]
    [InlineData("build my morning routine")]
    [InlineData("say good night to mom")]
    [InlineData("vou dormir mais tarde")]
    [InlineData("passear com o cachorro amanhã")]
    public void ATimeThatTheMessageDoesNotNameStaysSuggested(string message)
    {
        var sent = TimedCreate("""{"due_time":"17:00","suggested_fields":["due_time"]}""", message);

        sent.GetProperty("suggested_fields").GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData("take 2 pills every morning", "{}")]
    [InlineData("stretch in the morning and read at night", "{}")]
    [InlineData("finish the report until tomorrow morning", "{}")]
    [InlineData("dormir todo dia cedo", "{}")]
    [InlineData("call mom in the morning", "{\"due_end_time\":\"10:00\"}")]
    [InlineData("call mom in the morning", "{\"is_general\":true}")]
    public void ACreateTakesNoUsualTimeWhenThePartOfTheDayDoesNotGiveOne(string message, string arguments)
    {
        TimedCreate(arguments, message).TryGetProperty("due_time", out _).Should().BeFalse();
    }

    [Fact]
    public void OnlyACreateOfOneHabitTakesTheUsualTime()
    {
        var several = Keep("bulk_create_habits", """{"habits":[{"title":"Stretch"},{"title":"Journal"}]}""", "every morning");
        var update = Keep("update_habit", """{"due_time":"08:00","suggested_fields":["due_time"]}""", "move it to the morning");

        several.GetProperty("habits").EnumerateArray().Should().OnlyContain(habit => habit.EnumerateObject().All(property => property.Name != "due_time"));
        update.GetProperty("suggested_fields").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task ChangeList_TwoOneHabitCreatesOfOneRoundTakeNoUsualTime()
    {
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);
        static object Change(string title) => new
        {
            request_actions = new[] { "create" },
            habits = new[] { new { title, frequency_unit = "Day", frequency_quantity = 1 } }
        };

        var run = await RunChangeListAsync("en",
            _ => ChangeList(null, true, ("stretch", create.Name, Change("Stretch")), ("journal", create.Name, Change("Journal"))),
            _ => [Text("en")], arrange: (store, _) => HoldWritesIn(store, create, single),
            message: "stretch every morning and journal", tools: [create, single]);

        var items = run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items;
        items.Should().HaveCount(2).And.OnlyContain(item => item.Fields.All(field => field.Field != "due_time"));
    }

    [Fact]
    public async Task TwoCreateHabitCallsOfOneRoundTakeNoUsualTime()
    {
        SetupResolutionAccount();
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);
        var handler = CreateHandler(create, single);
        var held = HoldReplayWrites(create, single);
        SetupAiResponse(new AiResponse
        {
            ToolCalls = [.. new[] { "Stretch", "Journal" }.Select(title => new AiToolCall(single.Name, title,
                JsonSerializer.SerializeToElement(new { title, frequency_unit = "Day", frequency_quantity = 1 })))],
            ConversationContext = TestConversationContext
        });
        ReplyToReplay("Review the changes.");

        var result = await handler.Handle(new ProcessUserChatCommand(UserId, "stretch every morning and journal"), default);

        result.IsSuccess.Should().BeTrue(result.Error);
        held.Should().ContainSingle().Which.Arguments.GetProperty("habits").EnumerateArray().Should().HaveCount(2)
            .And.OnlyContain(habit => habit.EnumerateObject().All(property => property.Name != "due_time"));
    }

    [Theory]
    [InlineData("lunch walk at noon every day", "12:00")]
    [InlineData("walk the dog every afternoon", "15:00")]
    [InlineData("read every evening", "20:00")]
    public void EachPartOfTheDayGivesItsUsualTime(string message, string time) =>
        TimedCreate("{}", message).GetProperty("due_time").GetString().Should().Be(time);

    [Theory]
    [InlineData("05:00", 0)]
    [InlineData("11:59", 0)]
    [InlineData("08:00:00", 0)]
    [InlineData("04:59", 1)]
    public void OnlyATimeInsideThePartOfTheDayIsRequested(string time, int suggested) =>
        TimedCreate($$"""{"due_time":"{{time}}","suggested_fields":["due_time"]}""", "stretch every morning")
            .GetProperty("suggested_fields").GetArrayLength().Should().Be(suggested);

    [Theory]
    [InlineData("""{"title":"Read"}""", "read a book")]
    [InlineData("""{"title":"Read","due_time":"09:30"}""", "read every morning")]
    public void ACallWithNothingToKeepComesBackAsSent(string arguments, string message)
    {
        var call = Call("create_habit", arguments);

        ProactiveProposal.KeepRequestedSchedule(call, message).Should().BeSameAs(call);
    }

    [Theory]
    [InlineData("""{"due_time":"09:30"}""", "09:30")]
    [InlineData("""{"scheduled_reminders":[{"when":"same_day","time":"07:00"}]}""", null)]
    [InlineData("""{"sub_habits":[{"title":"Stretch"}]}""", null)]
    [InlineData("""{"habit_id":"0f8fad5b-d9cb-469f-a165-70867728950e"}""", null)]
    public void ACreateThatHoldsATimeOrAHabitKeepsItsOwnTime(string arguments, string? time)
    {
        var args = TimedCreate(arguments, "stretch every morning");

        (args.TryGetProperty("due_time", out var due) ? due.GetString() : null).Should().Be(time);
    }

    [Fact]
    public void ABulkCreateOfOneHabitTakesTheUsualTimeOnThatHabit()
    {
        var args = Keep("bulk_create_habits", """{"habits":[{"title":"Stretch"}]}""", "stretch every morning");

        args.GetProperty("habits")[0].GetProperty("due_time").GetString().Should().Be("08:00");
        args.TryGetProperty("due_time", out _).Should().BeFalse();
    }

    [Fact]
    public void CreatedHabitsCountsEachNewHabitOfTheRound() => ProactiveProposal.CreatedHabits([
        Call("create_habit", "{}"), Call("create_sub_habit", "{}"),
        Call("bulk_create_habits", """{"habits":[{},{},{}]}"""), Call("update_habit", "{}")]).Should().Be(5);

    [Theory]
    [InlineData("bulk_create_habits", """{"habits":[{"frequency_unit":"Day","suggested_fields":["frequency_unit"]},{"frequency_unit":"Day","suggested_fields":["frequency_unit"]}]}""")]
    [InlineData("update_habit", """{"habit":{"frequency_unit":"Day","suggested_fields":["frequency_unit"]},"sub_habits":[{"frequency_unit":"Day","suggested_fields":["frequency_unit"]}]}""")]
    public void EveryNestedHabitKeepsItsStatedFrequency(string operation, string arguments) =>
        Keep(operation, arguments, "do it daily").GetRawText().Should().NotContain("[\"frequency_unit\"]");

    [Fact]
    public void ASentTimeDecidesOverASuggestedValue() =>
        TimedCreate("""{"due_time":"08:00","suggested_fields":{"due_time":"21:00"}}""", "stretch every morning")
            .GetProperty("suggested_fields").TryGetProperty("due_time", out _).Should().BeFalse();

    [Fact]
    public void ASuggestedTimeInsideThePartOfTheDayIsRequested() =>
        Keep("bulk_create_habits", """{"habits":[{"suggested_fields":{"due_time":"08:30"}},{"suggested_fields":{"due_time":"08:30"}}]}""",
            "stretch and journal every morning").GetProperty("habits").EnumerateArray()
            .Select(habit => habit.TryGetProperty("due_time", out var due) ? due.GetString() : null)
            .Should().Equal("08:30", "08:30");

    private static AiToolCall Call(string operation, string arguments) =>
        new(operation, "call", JsonDocument.Parse(arguments).RootElement.Clone());

    private static JsonElement TimedCreate(string arguments, string message) => Keep("create_habit", arguments, message);

    private static JsonElement Keep(string operation, string arguments, string message) =>
        ProactiveProposal.KeepRequestedSchedule(Call(operation, arguments), message).Args;
}
