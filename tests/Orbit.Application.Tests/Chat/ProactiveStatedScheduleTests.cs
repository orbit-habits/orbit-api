using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Application.Tests.Chat.Tools;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public sealed class ProactiveStatedScheduleTests
{
    [Theory]
    [InlineData("Create a habit Read, 3 times a week")]
    [InlineData("I want to read three times a week, add it")]
    [InlineData("new habit: Read, 3x per week")]
    [InlineData("Cria um hábito Ler, 3 vezes por semana")]
    [InlineData("quero ler três vezes por semana, adiciona aí")]
    [InlineData("novo hábito: Ler, 3x por semana")]
    public async Task PreviewShowsAStatedCountPerWeekAsRequested(string message)
    {
        using var pipeline = new ChatToolPipeline();
        var client = new AgentClientContext(SupportsParts: true, SupportsPendingOperationChanges: true,
            SupportsProactiveOffers: true, ConversationId: Guid.NewGuid());
        pipeline.UserDates.GetUserTimeZoneAsync(pipeline.User.Id, Arg.Any<CancellationToken>()).Returns(TimeZoneInfo.Utc);
        var previewer = new PendingOperationChangePreviewer(Substitute.For<IGenericRepository<Habit>>(),
            Substitute.For<IGenericRepository<Goal>>(), Substitute.For<IGenericRepository<Tag>>(), pipeline.UserDates,
            new AiToolRegistry([new BulkCreateHabitsTool(pipeline.Mediator)]));
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits", """
            {"habits":[{"title":"Read","emoji":"📚","frequency_unit":"Week","frequency_quantity":3,"is_flexible":true,
            "days":[],"suggested_fields":["emoji","is_flexible","frequency_unit","frequency_quantity"]}]}
            """), message);

        var result = await previewer.PreviewAsync(pipeline.User.Id, call.Name, call.Args, clientContext: client);

        result.IsSuccess.Should().BeTrue(result.Error);
        var rows = result.Value!.Items!.Single().Fields;
        rows.Where(row => row.Field is "frequency_unit" or "frequency_quantity" or "is_flexible")
            .Should().HaveCount(3).And.OnlyContain(row => row.Provenance == "requested");
        rows.Single(row => row.Field == "emoji").Provenance.Should().Be("suggested");
    }

    [Theory]
    [InlineData("Read once a week", "Week", 1)]
    [InlineData("Read twice a month", "Month", 2)]
    [InlineData("Read 4 days a week", "Week", 4)]
    [InlineData("Read 2 times weekly", "Week", 2)]
    [InlineData("Ler duas vezes na semana", "Week", 2)]
    [InlineData("Ler 5 vezes ao mês", "Month", 5)]
    [InlineData("Read every 2 weeks", "Week", 2)]
    [InlineData("Read every other day", "Day", 2)]
    [InlineData("Ler a cada 3 semanas", "Week", 3)]
    [InlineData("Ler dia sim, dia não", "Day", 2)]
    public void AStatedFrequencyStaysRequestedOnAnUpdate(string message, string unit, int quantity)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("update_habit",
            $$"""{"frequency_unit":"{{unit}}","frequency_quantity":{{quantity}},"suggested_fields":["frequency_unit","frequency_quantity"]}"""),
            message);

        Suggested(call.Args).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Create a habit Read")]
    [InlineData("Read 2 times a week")]
    [InlineData("Read 3 times a month")]
    [InlineData("Read for 3 weeks")]
    public void AFrequencyThatThePersonDidNotStateStaysSuggested(string message)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit",
            """{"title":"Read","frequency_unit":"Week","frequency_quantity":3,"is_flexible":true,"suggested_fields":["frequency_unit","frequency_quantity","is_flexible"]}"""),
            message);

        Suggested(call.Args).Should().Equal("frequency_unit", "frequency_quantity", "is_flexible");
    }

    [Theory]
    [InlineData("Read 3 times a week", ",\"is_flexible\":false")]
    [InlineData("Read 3 times a week", "")]
    [InlineData("Read every 3 weeks", ",\"is_flexible\":true")]
    public void AStatedNumberOfTheOtherScheduleKindStaysSuggested(string message, string flexible)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit",
            $$"""{"title":"Read","frequency_unit":"Week","frequency_quantity":3{{flexible}},"suggested_fields":["frequency_unit","frequency_quantity","is_flexible"]}"""),
            message);

        Suggested(call.Args).Should().Equal("frequency_unit", "frequency_quantity", "is_flexible");
    }

    [Fact]
    public void OnceAWeekStaysRequestedOnAWeeklyCreate()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit",
            """{"title":"Read","frequency_unit":"Week","frequency_quantity":1,"suggested_fields":["frequency_unit","frequency_quantity"]}"""),
            "Read once a week");

        Suggested(call.Args).Should().BeEmpty();
    }

    [Fact]
    public void AStatedFrequencyStaysRequestedOnASubHabitCreate()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_sub_habit",
            """{"parent_habit_id":"0f8fad5b-d9cb-469f-a165-70867728950e","title":"Stretch","frequency_unit":"Week","frequency_quantity":3,"is_flexible":true,"suggested_fields":["frequency_unit","frequency_quantity","is_flexible"]}"""),
            "Add Stretch 3 times a week under Workout");

        Suggested(call.Args).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Gym on Mondays and Fridays", true)]
    [InlineData("Gym mon/fri", true)]
    [InlineData("Academia às segundas e sextas-feiras", true)]
    [InlineData("Gym on Mondays", false)]
    public void NamedWeekdaysStayRequestedOnlyWhenTheMessageNamesEachOne(string message, bool stated)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_update_habits",
            """{"updates":{"frequency_unit":"Day","frequency_quantity":1,"days":["Monday","Friday"],"suggested_fields":["days","frequency_unit","frequency_quantity"]}}"""),
            message);

        Suggested(call.Args.GetProperty("updates")).Should().HaveCount(stated ? 0 : 3);
    }

    [Fact]
    public void AStatedWeekIntervalOfNamedDaysStaysRequested()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit",
            """{"title":"Gym","frequency_unit":"Day","frequency_quantity":1,"days":["Monday"],"interval_weeks":2,"suggested_fields":["days","interval_weeks"]}"""),
            "Gym every 2 weeks on Monday");

        Suggested(call.Args).Should().BeEmpty();
    }

    [Theory]
    [InlineData("academia segunda quarta e sexta")]
    [InlineData("vou na academia de 2a 4a e 6a.. marca ai")]
    [InlineData("cria academia seg, qua e sex")]
    [InlineData("gym on monday wednesday and friday")]
    public void WeekdaysThatTheMessageNamesBecomeTheDaysOfANewHabit(string message)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits",
            """{"habits":[{"title":"Academia","frequency_unit":"Week","frequency_quantity":3,"is_flexible":true,"days":null,"suggested_fields":["frequency_unit","frequency_quantity","is_flexible"]}]}"""),
            message);

        var habit = call.Args.GetProperty("habits")[0];
        habit.GetProperty("frequency_unit").GetString().Should().Be("Day");
        habit.GetProperty("frequency_quantity").GetInt32().Should().Be(1);
        habit.TryGetProperty("is_flexible", out _).Should().BeFalse();
        habit.GetProperty("days").EnumerateArray().Select(day => day.GetString())
            .Should().Equal("Monday", "Wednesday", "Friday");
        Suggested(habit).Should().BeEmpty();
    }

    [Theory]
    [InlineData("toda 5a tenho que botar o reciclavel pra fora", "Week", "null")]
    [InlineData("toda 5a tenho que botar o reciclavel pra fora", "Week", "[]")]
    [InlineData("toda 5a tenho que botar o reciclavel pra fora", "Day", """["Friday"]""")]
    [InlineData("take the recycling out every thursday", "Week", "null")]
    public void OneWeekdayThatTheMessageNamesBecomesTheDayOfANewHabit(string message, string unit, string days)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits",
            $$"""{"habits":[{"title":"Reciclável","frequency_unit":"{{unit}}","frequency_quantity":1,"is_flexible":{{(unit == "Week" ? "true" : "false")}},"days":{{days}},"suggested_fields":["emoji"]}]}"""),
            message);

        var habit = call.Args.GetProperty("habits")[0];
        habit.GetProperty("frequency_unit").GetString().Should().Be("Day");
        habit.GetProperty("days").EnumerateArray().Select(day => day.GetString()).Should().Equal("Thursday");
    }

    [Theory]
    [InlineData("correr uma vez por semana, a partir de segunda", "Week", "null")]
    [InlineData("separar o lixo na véspera de quinta", "Day", """["Wednesday"]""")]
    [InlineData("estudar com a 5a série toda sexta", "Day", """["Friday"]""")]
    public void ADayThatOnlySurroundsTheScheduleChangesNothing(string message, string unit, string days)
    {
        var sent = $$"""{"habits":[{"title":"Correr","frequency_unit":"{{unit}}","frequency_quantity":1,"is_flexible":true,"days":{{days}}}]}""";

        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits", sent), message);

        call.Args.GetRawText().Should().Be(sent);
    }

    [Theory]
    [InlineData("Read 3 times a week")]
    [InlineData("academia segunda e sexta")]
    [InlineData("quero ter 3 hábitos de academia")]
    public void ACountForEachWeekStaysWhenTheMessageDoesNotNameThatManyWeekdays(string message)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit",
            """{"title":"Read","frequency_unit":"Week","frequency_quantity":3,"is_flexible":true}"""), message);

        call.Args.GetProperty("frequency_unit").GetString().Should().Be("Week");
        call.Args.TryGetProperty("days", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("bota meditação ai, é todo santo dia")]
    [InlineData("medita todos os santos dias")]
    [InlineData("meditar todo dia")]
    public void AnEveryDayRequestKeepsItsFrequencyRequested(string message)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits",
            """{"habits":[{"title":"Meditação","frequency_unit":"Day","frequency_quantity":1,"suggested_fields":["frequency_unit","frequency_quantity"]}]}"""),
            message);

        Suggested(call.Args.GetProperty("habits")[0]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("adiciona corrida, duas por semana ta bom")]
    [InlineData("bota correr ai, 2 vezes semanais")]
    [InlineData("running, two a week is enough")]
    [InlineData("correr 2 x semana sem dia fixo")]
    public void ACountForEachWeekStaysRequestedInEachFormOfTheMessage(string message)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits",
            """{"habits":[{"title":"Corrida","frequency_unit":"Week","frequency_quantity":2,"is_flexible":true,"suggested_fields":["frequency_unit","frequency_quantity","is_flexible"]}]}"""),
            message);

        Suggested(call.Args.GetProperty("habits")[0]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("update_habit", "move my walk to 7pm", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[15]}""")]
    [InlineData("update_habit", "can you set my walk for seven in the evening?", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[15]}""")]
    [InlineData("bulk_update_habits", "caminhada -> 19h", """{"items":[{"habit_id":"w","updates":{"due_time":"19:00","reminder_enabled":true,"reminder_times":[15]}}]}""")]
    public void AnUpdateToAnotherTimeAddsNoReminder(string name, string message, string args)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call(name, args), message);

        call.Args.GetRawText().Should().Contain("due_time").And.NotContain("reminder");
    }

    [Theory]
    [InlineData("move my walk to 7pm and remind me", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[15]}""")]
    [InlineData("caminhada às 19h, me avisa antes", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[15]}""")]
    [InlineData("sim", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[15]}""")]
    [InlineData("move my walk to 7pm", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[30]}""")]
    [InlineData("move my walk to 7pm", """{"habit_id":"w","due_time":"19:00","reminder_enabled":true,"reminder_times":[15],"suggested_fields":["reminder_enabled","reminder_times"]}""")]
    public void AnUpdateKeepsAReminderThatIsRequestedOrSuggested(string message, string args)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("update_habit", args), message);

        call.Args.GetRawText().Should().Contain("reminder_times");
    }

    private static AiToolCall Call(string name, string args) =>
        new(name, "call", JsonDocument.Parse(args).RootElement.Clone());

    private static IEnumerable<string?> Suggested(JsonElement node) =>
        node.GetProperty("suggested_fields").EnumerateArray().Select(name => name.GetString());

    [Theory]
    [InlineData(true, "emoji")]
    [InlineData(false, "emoji,due_date,due_time")]
    public void ADateAndATimeOfTheImageAreRequested(bool hasImage, string suggested)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits",
            """{"habits":[{"title":"Cinema","emoji":"🎬","frequency_unit":"OneTime","due_date":"2027-01-07","due_time":"21:15","suggested_fields":["emoji","due_date","due_time"]}]}"""),
            "create this for me", hasImage: hasImage);

        string.Join(',', call.Args.GetProperty("habits")[0].GetProperty("suggested_fields").EnumerateArray().Select(name => name.GetString()))
            .Should().Be(suggested);
    }

    [Theory]
    [InlineData("cria estudar as 19h todos os dias.. me avisa meia hora antes", "emoji")]
    [InlineData("study every day at 7pm, remind me 30 minutes before", "emoji")]
    [InlineData("me lembra de estudar todo dia às 19h", "emoji,reminder_times")]
    [InlineData("estudar todo dia às 19h", "emoji,reminder_enabled,reminder_times")]
    public void TheReminderThatTheMessageAsksForIsRequested(string message, string suggested)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits",
            """{"habits":[{"title":"Estudar","emoji":"📚","frequency_unit":"Day","frequency_quantity":1,"due_time":"19:00","reminder_enabled":true,"reminder_times":[30],"suggested_fields":["emoji","reminder_enabled","reminder_times"]}]}"""),
            message);

        string.Join(',', call.Args.GetProperty("habits")[0].GetProperty("suggested_fields").EnumerateArray().Select(name => name.GetString()))
            .Should().Be(suggested);
    }
}
