#pragma warning disable OPENAI001

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenAI.Responses;
using Orbit.Domain.Enums;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.AI;

namespace Orbit.Infrastructure.Tests.Services;

public sealed class AiProactiveCheckinMessageServiceTests
{
    private const string Good = "Hoje, lembre-se de se hidratar, treinar e enviar os documentos.";

    private static readonly DayTask[] Day =
    [
        new("Water - 1.18L", "Water", new(9, 0)),
        new("DPS", "Apartment > Electrical work", IsLate: true),
        new("Legs", "Workout", new(18, 30))
    ];

    public static TheoryData<ProactiveTrigger, string, string, string> Buttons() => new()
    {
        { ProactiveTrigger.RestartAfterMiss, "en", "Get back to a habit", "Show my habits for today and help me choose a small step to start again." },
        { ProactiveTrigger.RestartAfterMiss, "pt-BR", "Retomar um hábito", "Mostre meus hábitos de hoje e me ajude a escolher um passo pequeno para retomar." },
        { ProactiveTrigger.EveningCheckin, "en", "See today's habits", "Show today's habits I have not logged yet and help me pick one." },
        { ProactiveTrigger.EveningCheckin, "pt-BR", "Ver hábitos de hoje", "Mostre os hábitos de hoje que ainda não registrei e me ajude a escolher um." },
        { ProactiveTrigger.BusyCalendarDay, "en", "Shape my day", "Look at my calendar and habits for today and help me choose a step that fits." },
        { ProactiveTrigger.BusyCalendarDay, "pt-BR", "Organizar meu dia", "Veja meu calendário e meus hábitos de hoje e me ajude a escolher um passo que caiba no dia." },
        { ProactiveTrigger.GoalBehind, "en", "See next step", "Look at my goal \"Learn\" and help me choose the next step based on its current progress." },
        { ProactiveTrigger.GoalBehind, "pt-BR", "Ver próximo passo", "Veja minha meta \"Learn\" e me ajude a escolher o próximo passo com base no progresso atual." },
        { ProactiveTrigger.WeeklyReview, "en", "Review my week", "Show my weekly retrospective from October 7 to October 13." },
        { ProactiveTrigger.WeeklyReview, "pt-BR", "Rever minha semana", "Mostre minha retrospectiva da semana de 7 de outubro a 13 de outubro." },
        { ProactiveTrigger.MorningPlan, "en", "See my day", "Show my scheduled habits for today and help me choose where to start." },
        { ProactiveTrigger.MorningPlan, "pt-BR", "Ver meu dia", "Mostre meus hábitos previstos para hoje e me ajude a escolher por onde começar." }
    };

    private static ProactiveFacts Facts(ProactiveTrigger trigger) => trigger switch
    {
        ProactiveTrigger.BusyCalendarDay => new(trigger, [], TimedEventCount: 4, TimedMinutes: 240),
        ProactiveTrigger.GoalBehind => new(trigger, [], GoalId: Guid.NewGuid(), GoalTitle: "Learn", TrackingStatus: "behind"),
        ProactiveTrigger.WeeklyReview => new(trigger, ["Read"], PeriodFrom: new(2030, 10, 7), PeriodTo: new(2030, 10, 13),
            TotalCompletions: 5, TotalScheduled: 7, WeekHabits: [new(5, 7, 3)]),
        _ => new(trigger, Day.Select(task => task.Title).ToList(), HabitCount: Day.Length)
    };

    [Theory]
    [MemberData(nameof(Buttons))]
    public async Task EachMoment_ShowsTheWordsOfTheAiWithItsOwnButton(ProactiveTrigger trigger, string language, string label, string prompt)
    {
        var message = await Service(_ => Reply(Good, 0, 2)).GenerateAsync(Facts(trigger), Day, language, default);

        message!.Text.Should().Be(Good);
        message.ActionLabel.Should().Be(label);
        message.ActionPrompt.Should().Be(prompt);
        message.NamedHabits.Should().Equal(AiProactiveCheckinMessageService.NamesTasks(trigger) ? ["Water - 1.18L", "Legs"] : []);
    }

    [Fact]
    public async Task TheAiReadsEachOpenTaskWithItsGroupTimeAndDelay()
    {
        string? body = null;
        await Service(_ => Reply(Good, 0), request => body = request).GenerateAsync(Facts(ProactiveTrigger.MorningPlan), Day, "pt-BR", default);

        using var request = JsonDocument.Parse(body!);
        var prompt = request.RootElement.GetProperty("input")[1].GetProperty("content")[0].GetProperty("text").GetString()!;
        prompt.Should().Contain("""{"n":0,"title":"Water - 1.18L","group":"Water","time":"09:00"}""")
            .And.Contain("""{"n":1,"title":"DPS","group":"Apartment > Electrical work","late":true}""");
    }

    [Theory]
    [InlineData("Escolha “Water - 1.18L” e mais 69.")]
    [InlineData("Hoje, beba Water - 1.18L e treine as pernas.")]
    [InlineData("Hoje, lembre-se de se hidratar e de mais 69 coisas.")]
    [InlineData("Hoje, lembre-se de se hidratar. Depois, treine as pernas.")]
    [InlineData("")]
    public async Task ASentenceThatCannotBeShown_GoesBackToTheAiAndNoFixedSentenceTakesItsPlace(string bad)
    {
        var requests = new List<string>();
        var recovered = await Service(attempt => attempt == 1 ? Reply(bad, 0) : Reply(Good, 0), requests.Add)
            .GenerateAsync(Facts(ProactiveTrigger.MorningPlan), Day, "pt-BR", default);
        recovered!.Text.Should().Be(Good);
        requests.Should().HaveCount(2);
        requests[1].Should().Contain("Your last answer cannot be shown, because ");

        requests.Clear();
        (await Service(_ => Reply(bad, 0), requests.Add).GenerateAsync(Facts(ProactiveTrigger.MorningPlan), Day, "pt-BR", default))
            .Should().BeNull();
        requests.Should().HaveCount(TodayLine.Attempts);
    }

    [Theory]
    [InlineData()]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task ASentenceThatNamesNoOpenTaskOfTheDay_IsNotShown(params int[] tasks) =>
        (await Service(_ => Reply(Good, tasks)).GenerateAsync(Facts(ProactiveTrigger.EveningCheckin), Day, "pt-BR", default)).Should().BeNull();

    [Fact]
    public async Task ALongSentence_IsWrittenAgainAndTheShortestOneStaysWhenEachOneIsLong()
    {
        var facts = Facts(ProactiveTrigger.MorningPlan);
        string[] replies = [$"{Line(110)}", $"{Line(80)}", $"{Line(95)}"];
        (await Service(attempt => Reply(replies[attempt - 1], 0)).GenerateAsync(facts, Day, "en", default))!.Text.Should().Be(replies[1]);
        (await Service(attempt => Reply(attempt == 1 ? replies[0] : Good, 0)).GenerateAsync(facts, Day, "en", default))!.Text.Should().Be(Good);
        (await Service(_ => Reply(Line(ProactiveRules.MaxTextLength + 1), 0)).GenerateAsync(facts, Day, "en", default)).Should().BeNull();
    }

    [Theory]
    [InlineData(ProactiveTrigger.EveningCheckin, "Ainda dá tempo de treinar as pernas às 18h30.", true)]
    [InlineData(ProactiveTrigger.EveningCheckin, "Ainda dá tempo de treinar as pernas às 6 e meia.", false)]
    [InlineData(ProactiveTrigger.EveningCheckin, "Ainda dá tempo de treinar as pernas às 19h30.", false)]
    [InlineData(ProactiveTrigger.WeeklyReview, "Você leu em 5 dos 7 dias, bem mais que na semana anterior.", true)]
    [InlineData(ProactiveTrigger.WeeklyReview, "Você leu em 6 dos 7 dias, bem mais que na semana anterior.", false)]
    [InlineData(ProactiveTrigger.BusyCalendarDay, "Com 4 eventos hoje, que tal treinar no fim da tarde?", true)]
    public async Task ANumber_IsShownOnlyWhenTheFactsHaveIt(ProactiveTrigger trigger, string text, bool shown) =>
        (await Service(_ => Reply(text, 2)).GenerateAsync(Facts(trigger), Day, "pt-BR", default))?.Text.Should().Be(shown ? text : null);

    [Fact]
    public async Task ADayWithNothingOpen_AsksForNoSentence()
    {
        var calls = 0;
        (await Service(_ => Reply(Good, 0), _ => calls++).GenerateAsync(Facts(ProactiveTrigger.MorningPlan), [], "en", default)).Should().BeNull();
        calls.Should().Be(0);
    }

    [Fact]
    public async Task AProviderThatIsDown_GivesNoSentence() =>
        (await Service(_ => throw new HttpRequestException("Unavailable"))
            .GenerateAsync(Facts(ProactiveTrigger.MorningPlan), Day, "en", default)).Should().BeNull();

    private static string Line(int length) => string.Concat(Enumerable.Repeat("drink water ", 20))[..(length - 1)].TrimEnd().PadRight(length - 1, 'x') + ".";

    private static string Reply(string text, params int[] tasks) => JsonSerializer.Serialize(new { text, tasks });

    private static AiProactiveCheckinMessageService Service(Func<int, string> reply, Action<string>? captureRequest = null)
    {
        var client = new ResponsesClient(new ApiKeyCredential("test-key"), new ResponsesClientOptions
        {
            Endpoint = new Uri("https://orbit.test/v1"),
            RetryPolicy = new ClientRetryPolicy(0),
            Transport = new HttpClientPipelineTransport(new HttpClient(new ResponseHandler(reply, captureRequest)))
        });
        var completion = new AiCompletionClient(client, NullLogger<AiCompletionClient>.Instance, Substitute.For<IAiUsageRecorder>());
        return new(AiBudgetTestDouble.Wrap(completion), NullLogger<AiProactiveCheckinMessageService>.Instance);
    }

    private sealed class ResponseHandler(Func<int, string> reply, Action<string>? captureRequest) : HttpMessageHandler
    {
        private int calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            captureRequest?.Invoke(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(ResponsesTestData.Text(reply(++calls)), Encoding.UTF8, "application/json")
            };
        }
    }
}
