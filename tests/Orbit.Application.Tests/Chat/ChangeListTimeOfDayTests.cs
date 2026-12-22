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
/// (thomasluizon/orbit-tickets#2887).
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Fact]
    public async Task ChangeList_TheRecordedCreateWithNoTimePreviewsTheUsualTimeAsRequested()
    {
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);
        var recorded = new
        {
            request_actions = new[] { "create" },
            habits = new[]
            {
                new
                {
                    suggested_fields = new[] { "emoji" }, title = "Morning vitamins", emoji = "💊",
                    frequency_unit = "Day", frequency_quantity = 1, due_time = (string?)null, is_bad_habit = false,
                    is_general = false, is_flexible = false, reminder_enabled = (bool?)null,
                    reminder_times = (int[]?)null
                }
            }
        };
        var offers = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);

        var run = await RunChangeListAsync("en", _ => ChangeList(null, true, ("create", create.Name, recorded)),
            _ => [Text("en")], arrange: (store, _) => HoldWritesIn(store, offers, create, single),
            message: "morning vitamins, every day", tools: [create, single]);

        var fields = run.Result.Value.PendingOperations.Should().ContainSingle().Subject
            .Items.Should().ContainSingle().Subject.Fields;
        var time = fields.Should().ContainSingle(field => field.Field == "due_time").Subject;
        time.NewValue.Should().Be("08:00");
        time.Provenance.Should().Be("requested");
        fields.Single(field => field.Field == "emoji").Provenance.Should().Be("suggested");
    }

    /// <summary>
    /// Attempt human-create-morning-en-5-r1 of the must-pass run on api 2ba40c9d6 (thomasluizon/orbit-tickets#3045): the model sent no
    /// time and offered the default reminder in suggested_fields, so the preview held a reminder with no time.
    /// </summary>
    [Fact]
    public async Task ChangeList_TheRecordedCreateThatOffersTheDefaultReminderPreviewsTheUsualTimeAsRequested()
    {
        var create = new BulkCreateHabitsTool(_mediator);
        var single = new CreateHabitTool(_userDateService, _mediator);
        var recorded = new
        {
            request_actions = new[] { "create" },
            habits = new[]
            {
                new
                {
                    suggested_fields = new[] { "emoji", "reminder_enabled", "reminder_times" }, title = "Take morning vitamins", emoji = "💊",
                    frequency_unit = "Day", frequency_quantity = 1, due_time = (string?)null, is_bad_habit = false,
                    is_general = false, is_flexible = false, reminder_enabled = (bool?)true,
                    reminder_times = new[] { 15 }
                }
            }
        };
        var offers = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());
        _userDateService.GetUserTimeZoneAsync(UserId, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);

        var run = await RunChangeListAsync("en", _ => ChangeList(null, true, ("create", create.Name, recorded)),
            _ => [Text("en")], arrange: (store, _) => HoldWritesIn(store, offers, create, single),
            message: "morning vitamins, every day", tools: [create, single]);

        var fields = run.Result.Value.PendingOperations.Should().ContainSingle().Subject
            .Items.Should().ContainSingle().Subject.Fields;
        var time = fields.Should().ContainSingle(field => field.Field == "due_time").Subject;
        time.NewValue.Should().Be("08:00");
        time.Provenance.Should().Be("requested");
        fields.Single(field => field.Field == "reminder_enabled").Provenance.Should().Be("suggested");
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
    [InlineData("take 9 pills at 9 every morning")]
    [InlineData("meet at 9 every morning")]
    [InlineData("tomar remedio as 9 todo dia de manha")]
    [InlineData("stretch in the morning and read at night")]
    [InlineData("finish the report until tomorrow morning")]
    [InlineData("dormir todo dia cedo")]
    [InlineData("read a book every day")]
    public void ACreateTakesNoUsualTimeWhenThePartOfTheDayDoesNotGiveOne(string message) =>
        Keep("create_habit", "{}", message).TryGetProperty("due_time", out _).Should().BeFalse();

    [Theory]
    [InlineData("stretch every morning", "08:00")]
    [InlineData("take 2 pills every morning", "08:00")]
    [InlineData("walk 30 minutes every morning", "08:00")]
    [InlineData("tomar 2 comprimidos todo dia de manha", "08:00")]
    [InlineData("lunch walk at noon every day", "12:00")]
    [InlineData("walk the dog every afternoon", "15:00")]
    [InlineData("walk the dog every day late afternoon", "17:00")]
    [InlineData("read every evening", "20:00")]
    public void EachPartOfTheDayGivesItsUsualTime(string message, string time) =>
        Keep("create_habit", "{}", message).GetProperty("due_time").GetString().Should().Be(time);

    [Theory]
    [InlineData("""{"due_time":"09:30"}""")]
    [InlineData("""{"due_end_time":"10:00"}""")]
    [InlineData("""{"reminder_times":[15]}""")]
    [InlineData("""{"scheduled_reminders":[{"when":"same_day","time":"07:00"}]}""")]
    [InlineData("""{"relative_reminders":[{"minutes_before":30}]}""")]
    [InlineData("""{"repeat_reminder":{"interval_minutes":60}}""")]
    [InlineData("""{"sub_habits":[{"title":"Stretch"}]}""")]
    [InlineData("""{"habit_id":"0f8fad5b-d9cb-469f-a165-70867728950e"}""")]
    [InlineData("""{"is_general":true}""")]
    [InlineData("""{"reminder_enabled":true}""")]
    public void ACreateThatHoldsATimeOrAHabitKeepsItsOwnTime(string arguments)
    {
        var call = Call("create_habit", arguments);

        ProactiveProposal.KeepRequestedSchedule(call, "stretch every morning").Should().BeSameAs(call);
    }

    [Theory]
    [InlineData("""{"reminder_enabled":true,"reminder_times":[15],"suggested_fields":["emoji","reminder_enabled","reminder_times"]}""")]
    [InlineData("""{"reminder_enabled":true,"reminder_times":[15],"suggested_fields":["reminder_enabled","reminder_times"]}""")]
    public void ACreateWhoseOnlyReminderIsOfferedBySuggestionTakesTheUsualTime(string arguments) =>
        Keep("create_habit", arguments, "morning vitamins, every day").GetProperty("due_time").GetString().Should().Be("08:00");

    [Theory]
    [InlineData("""{"reminder_enabled":true,"reminder_times":[15],"suggested_fields":["emoji"]}""")]
    [InlineData("""{"reminder_enabled":true,"reminder_times":[15],"suggested_fields":["reminder_enabled"]}""")]
    [InlineData("""{"reminder_enabled":true,"reminder_times":[15],"scheduled_reminders":[{"when":"same_day","time":"07:00"}],"suggested_fields":["reminder_enabled","reminder_times"]}""")]
    public void ACreateWhoseReminderThePersonOwnsKeepsItsOwnTime(string arguments) =>
        Keep("create_habit", arguments, "morning vitamins, every day").TryGetProperty("due_time", out _).Should().BeFalse();

    [Fact]
    public void ACreateThatSaysNoReminderTakesTheUsualTime() =>
        Keep("create_habit", """{"reminder_enabled":false,"reminder_times":[],"is_general":false}""", "stretch every morning")
            .GetProperty("due_time").GetString().Should().Be("08:00");

    [Fact]
    public void OnlyACreateOfOneHabitTakesTheUsualTime()
    {
        var several = Keep("bulk_create_habits", """{"habits":[{"title":"Stretch"},{"title":"Journal"}]}""", "every morning");
        var update = Keep("update_habit", "{}", "move it to the morning");

        several.GetProperty("habits").EnumerateArray().Should()
            .OnlyContain(habit => habit.EnumerateObject().All(property => property.Name != "due_time"));
        update.TryGetProperty("due_time", out _).Should().BeFalse();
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
        Call("create_habit", "{}"), Call("create_sub_habit", "{}"), Call("bulk_create_habits", """{"habits":[{},{},{}]}"""),
        Call("bulk_create_habits", """{"habits":null}"""), Call("bulk_create_habits", "[]"), Call("update_habit", "{}")])
        .Should().Be(5);

    [Fact]
    public void ACreateThatTakesTheUsualTimeAlsoKeepsItsStatedFrequency()
    {
        var args = Keep("create_habit", """{"frequency_unit":"Day","suggested_fields":["frequency_unit"]}""", "stretch every morning");

        args.GetProperty("due_time").GetString().Should().Be("08:00");
        args.GetProperty("suggested_fields").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void AOneTimeTaskThatTakesTheUsualTimeAlsoTakesTheDefaultReminder()
    {
        var offers = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());

        var args = ProactiveProposal.PrepareRound(
            [Call("create_habit", """{"frequency_unit":"OneTime","due_date":"2026-12-20"}""")],
            "call mom tomorrow morning", offers).Should().ContainSingle().Subject.Args;

        args.GetProperty("due_time").GetString().Should().Be("08:00");
        args.GetProperty("reminder_times")[0].GetInt32().Should().Be(15);
    }

    [Fact]
    public void TheRecordedCreateKeepsItsMorningTimeAsRequested()
    {
        var habit = Keep("bulk_create_habits", """
            {"orbit_write_complete":true,"orbit_dismissed_offer_keys":[],"parent_habit_id":null,"habits":[
            {"suggested_fields":["emoji","due_time","reminder_enabled","reminder_times"],"title":"Tomar vitaminas",
            "emoji":"💊","frequency_unit":"Day","frequency_quantity":1,"due_time":"08:00","is_bad_habit":false,
            "is_general":false,"is_flexible":false,"reminder_enabled":true,"reminder_times":[15]}]}
            """, "vitaminas de manha, diario").GetProperty("habits")[0];

        habit.GetProperty("due_time").GetString().Should().Be("08:00");
        habit.GetProperty("suggested_fields").EnumerateArray().Select(field => field.GetString())
            .Should().Equal("emoji", "reminder_enabled", "reminder_times");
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
    public void EveryMeasuredPhrasingKeepsItsTime(string time, string message) =>
        Suggested(time, message).Should().Be(0);

    [Theory]
    [InlineData("17:00", "walk the dog every day")]
    [InlineData("17:00", "walk the dog in the morning")]
    [InlineData("08:00", "build my morning routine")]
    [InlineData("20:00", "say good night to mom")]
    [InlineData("17:00", "vou dormir mais tarde")]
    [InlineData("08:00", "dormir todo dia cedo")]
    [InlineData("08:00", "passear com o cachorro amanhã")]
    public void ATimeThatTheMessageDoesNotNameStaysSuggested(string time, string message) =>
        Suggested(time, message).Should().Be(1);

    [Theory]
    [InlineData("stretch every morning", "05:00", 0)]
    [InlineData("stretch every morning", "11:59", 0)]
    [InlineData("stretch every morning", "08:00:00", 0)]
    [InlineData("stretch every morning", "04:59", 1)]
    [InlineData("stretch every morning", "12:00", 1)]
    [InlineData("lunch walk at noon every day", "12:00", 0)]
    [InlineData("walk the dog every afternoon", "15:00", 0)]
    [InlineData("read every evening", "20:00", 0)]
    public void OnlyATimeInsideThePartOfTheDayIsRequested(string message, string time, int suggested) =>
        Suggested(time, message).Should().Be(suggested);

    [Fact]
    public void AnUpdateTimeStaysSuggested() =>
        Keep("update_habit", """{"due_time":"08:00","suggested_fields":["due_time"]}""", "move it to the morning")
            .GetProperty("suggested_fields").GetArrayLength().Should().Be(1);

    [Fact]
    public void ASentTimeDecidesOverASuggestedValue() =>
        Keep("create_habit", """{"due_time":"08:00","suggested_fields":{"due_time":"21:00"}}""", "stretch every morning")
            .GetProperty("suggested_fields").TryGetProperty("due_time", out _).Should().BeFalse();

    [Fact]
    public void ASuggestedTimeInsideThePartOfTheDayIsRequested() =>
        Keep("bulk_create_habits", """{"habits":[{"suggested_fields":{"due_time":"08:30"}},{"suggested_fields":{"due_time":"08:30"}}]}""",
            "stretch and journal every morning").GetProperty("habits").EnumerateArray()
            .Select(habit => habit.TryGetProperty("due_time", out var due) ? due.GetString() : null)
            .Should().Equal("08:30", "08:30");

    [Fact]
    public void TimesInTwoNestedPlacesOfOneCallAreBothRequested() =>
        Keep("create_habit", """{"habit":{"due_time":"08:00","suggested_fields":["due_time"]},"sub_habits":[{"due_time":"09:00","suggested_fields":["due_time"]}]}""",
            "stretch every morning").GetRawText().Should().NotContain("[\"due_time\"]");

    [Theory]
    [InlineData("""{"title":"Read"}""", "read a book")]
    [InlineData("""{"title":"Read","due_time":"09:30"}""", "read every morning")]
    public void ACallWithNothingToKeepComesBackAsSent(string arguments, string message)
    {
        var call = Call("create_habit", arguments);

        ProactiveProposal.KeepRequestedSchedule(call, message).Should().BeSameAs(call);
    }

    private static int Suggested(string time, string message) =>
        Keep("create_habit", $$"""{"due_time":"{{time}}","suggested_fields":["due_time"]}""", message)
            .GetProperty("suggested_fields").GetArrayLength();

    private static AiToolCall Call(string operation, string arguments) =>
        new(operation, "call", JsonDocument.Parse(arguments).RootElement.Clone());

    private static JsonElement Keep(string operation, string arguments, string message) =>
        ProactiveProposal.KeepRequestedSchedule(Call(operation, arguments), message).Args;
}
