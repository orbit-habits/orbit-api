using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>Replays <c>evals/astra/proactive-line.json</c> against the real template and the real guard, with no provider call.</summary>
public sealed class ProactiveLineEvalTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private sealed record EvalCase(string Id, string Language, ProactiveFacts Facts, string[] TemplateFacts,
        string ModelLine, string[] FactsNamed);

    private sealed record Corpus(EvalCase[] Cases);

    private static EvalCase[] Cases() => JsonSerializer.Deserialize<Corpus>(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "AstraDates", "proactive-line.json")), Json)!.Cases;

    public static TheoryData<string> CaseIds => [.. Cases().Select(c => c.Id)];

    [Theory]
    [MemberData(nameof(CaseIds))]
    public async Task Case_NamesARealFactInOneSentenceThatFitsTheHojeLine(string id)
    {
        var (_, language, facts, templateFacts, modelLine, factsNamed) = Cases().Single(c => c.Id == id);
        var service = AiProactiveCheckinMessageServiceTests.Service(modelLine,
            line: AiProactiveCheckinMessageServiceTests.Line(modelLine, facts));

        var template = AiProactiveCheckinMessageService.Template(facts, language).Text;
        var accepted = (await service.GenerateAsync(facts, language, facts.HabitTitles.ToList(), default)).Text;

        accepted.Should().NotBe(template, "the real guard accepts the model line");
        template.Should().ContainAll(templateFacts);
        accepted.Should().ContainAll(factsNamed);
        foreach (var text in new[] { template, accepted })
        {
            text.Length.Should().BeLessThanOrEqualTo(ProactiveRules.MaxLineLength, "the Hoje line shows two lines at 360 px");
            Regex.Matches(text, @"[.!?](?:\s|$)").Should().HaveCount(1);
        }
    }
}
