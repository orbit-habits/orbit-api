using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// A clock time that the person wrote is a requested value, never a suggestion of Orbit (thomasluizon/orbit-tickets#2896).
/// The phrasings are those of <c>human-create-nine-pm</c> and <c>human-create-reminder</c>.
/// </summary>
public sealed class StatedClockTimeTests
{
    private static readonly TimeOnly NinePm = new(21, 0);

    [Theory]
    [InlineData("read every day at 9pm")]
    [InlineData("daily reading 21:00")]
    [InlineData("add reading.. nine at night, every day")]
    [InlineData("i want to read at 9 in the evening each day")]
    [InlineData("new habit read, daily, 9 p.m.")]
    [InlineData("ler todo dia às 21h")]
    [InlineData("leitura diaria 21:00")]
    [InlineData("cria ler .. 9 da noite .. todo dia")]
    [InlineData("quero ler todos os dias as 9h da noite")]
    [InlineData("adiciona leitura, diariamente, 21 horas")]
    [InlineData("bota ler 21h todo dia")]
    [InlineData("read daily at 9 PM")]
    [InlineData("read daily at 21h00")]
    public void EachPhrasingOfNinePmStatesTheTime(string message) =>
        StatedTimeOfDay.StatesClockTime(message, NinePm).Should().BeTrue();

    [Theory]
    [InlineData("study every day at 7pm, remind me 30 minutes before")]
    [InlineData("daily study 19:00 with a reminder 30 min early")]
    [InlineData("i study daily at 19h, send me a notification 30 mins ahead")]
    [InlineData("estudar todo dia às 19h, me lembra 30 minutos antes")]
    [InlineData("todo dia estudo 7 da noite, manda notificação 30min antes")]
    [InlineData("adiciona estudar, diariamente 19h, lembrete meia hora antes")]
    public void EachPhrasingOfSevenPmStatesTheTime(string message) =>
        StatedTimeOfDay.StatesClockTime(message, new TimeOnly(19, 0)).Should().BeTrue();

    [Theory]
    [InlineData("wake up at 7:30 am", 7, 30)]
    [InlineData("wake up at 7:30am", 7, 30)]
    [InlineData("call mom at 12 am", 0, 0)]
    [InlineData("lunch at 12 pm", 12, 0)]
    [InlineData("acordar 6h30", 6, 30)]
    [InlineData("acordar às 6 da manhã", 6, 0)]
    [InlineData("dormir 11 da noite", 23, 0)]
    [InlineData("train at 5 in the afternoon", 17, 0)]
    public void OtherFormsStateTheirTime(string message, int hour, int minute) =>
        StatedTimeOfDay.StatesClockTime(message, new TimeOnly(hour, minute)).Should().BeTrue();

    [Theory]
    [InlineData("read 30 minutes before")]
    [InlineData("run 2x a week")]
    [InlineData("correr 2a e 4a")]
    [InlineData("track 80 habits")]
    [InlineData("drink 1.18L of water")]
    [InlineData("read 20 pages every day")]
    [InlineData("read twice a week")]
    [InlineData("ler 3 vezes por semana")]
    [InlineData("every 2 weeks")]
    public void ANumberWithAnotherMeaningIsNoClockTime(string message) =>
        StatedTimeOfDay.StatesClockTime(message).Should().BeFalse();

    [Fact]
    public void AnotherTimeIsNotTheStatedTime()
    {
        StatedTimeOfDay.StatesClockTime("read every day at 9pm", new TimeOnly(9, 0)).Should().BeFalse();
        StatedTimeOfDay.StatesClockTime("read every day at 21:30", NinePm).Should().BeFalse();
    }

    [Theory]
    [InlineData("daily reading 21:00")]
    [InlineData("leitura diaria 21:00")]
    [InlineData("bota ler 21h todo dia")]
    [InlineData("read every day at 9pm")]
    public void ACreateKeepsTheStatedTimeAsRequested(string message)
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit", Habit("21:00")), message);

        Suggested(call.Args).Should().Equal("emoji");
        call.Args.GetProperty("due_time").GetString().Should().Be("21:00");
    }

    [Fact]
    public void ABulkCreateKeepsTheStatedTimeAsRequested()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("bulk_create_habits", $$"""{"habits":[{{Habit("21:00")}}]}"""),
            "leitura diaria 21:00");

        Suggested(call.Args.GetProperty("habits")[0]).Should().Equal("emoji");
    }

    [Fact]
    public void ATimeThatTheMessageDoesNotStateStaysASuggestion()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit", Habit("21:00")), "read every day");

        Suggested(call.Args).Should().Equal("due_time", "emoji");
    }

    [Fact]
    public void AnotherTimeThanTheStatedOneStaysASuggestion()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("create_habit", Habit("08:00")), "read every day at 9pm");

        Suggested(call.Args).Should().Equal("due_time", "emoji");
    }

    [Fact]
    public void AnUpdateTakesTheClockTimeOfTheMessageAsRequested()
    {
        var call = ProactiveProposal.KeepRequestedSchedule(Call("update_habit", Habit("21:00")), "walk at 21:00");

        Suggested(call.Args).Should().Equal("emoji");
    }

    private static string Habit(string time) =>
        $$"""{"title":"Read","due_time":"{{time}}","frequency_unit":"Day","frequency_quantity":1,"suggested_fields":["due_time","emoji"]}""";

    private static AiToolCall Call(string name, string args) =>
        new(name, "call", JsonDocument.Parse(args).RootElement.Clone());

    private static IEnumerable<string?> Suggested(JsonElement node) =>
        node.GetProperty("suggested_fields").EnumerateArray().Select(name => name.GetString());
}
