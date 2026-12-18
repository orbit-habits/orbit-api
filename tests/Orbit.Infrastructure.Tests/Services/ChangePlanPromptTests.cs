using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.AI;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Services.Prompts.Sections.Static;
using Xunit.Abstractions;

namespace Orbit.Infrastructure.Tests.Services;

public class ChangePlanPromptTests(ITestOutputHelper output)
{
    /// <summary>
    /// The cap of the short static prompt in <c>o200k_base</c> tokens, set from the measured prompt with headroom. The
    /// composition form is the longer of the two forms.
    /// </summary>
    private const int ShortPromptTokenCap = 5_050;

    private static string ShortPrompt(SystemPromptBuilder builder, PromptBuildRequest request) =>
        builder.BuildStatic(request with { ChangePlan = true });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortPrompt_StaysWithinItsTokenCap(bool composition)
    {
        var builder = new SystemPromptBuilder();
        var request = new PromptBuildRequest([], BlockFirstComposition: composition);

        var shortTokens = O200kTokenCounter.Shared.CountTokens(ShortPrompt(builder, request));
        var oldTokens = O200kTokenCounter.Shared.CountTokens(builder.BuildStatic(request));
        output.WriteLine($"composition={composition}: short={shortTokens} old={oldTokens} cap={ShortPromptTokenCap}");

        shortTokens.Should().BeLessThanOrEqualTo(ShortPromptTokenCap);
        shortTokens.Should().BeLessThan(oldTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaticPrompts_StateTheWeekdayShapeAndTheTimeOfDayRule(bool changePlan)
    {
        var prompt = new SystemPromptBuilder().BuildStatic(new PromptBuildRequest([], ChangePlan: changePlan));

        prompt.Should().ContainAll(
            "frequency_unit=Day, frequency_quantity=1, days", "never Week", "final da tarde 17:00",
            "reminder_enabled=true and reminder_times=[15]");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortPrompt_HoldsTheActOrAskRuleOneTime(bool composition)
    {
        var prompt = ShortPrompt(new SystemPromptBuilder(), new PromptBuildRequest([], BlockFirstComposition: composition));

        prompt.Split("Act on the most likely interpretation. Ask only when two or more records fit equally and nothing in the message, the conversation or the account tells them apart, or when a required value has no sensible default. Never ask what the preview lets the person edit.", StringSplitOptions.None).Should().HaveCount(2);
    }

    [Fact]
    public void ShortPrompt_TellsTheModelWhenNoQuestionIsNeeded()
    {
        var prompt = ShortPrompt(new SystemPromptBuilder(), new PromptBuildRequest([]));

        prompt.Should().ContainAll(
            "A read request never needs a question.",
            "A new habit with a title and a schedule never needs a question.",
            "the answer settles that question only. Write at once every change that the first request of the conversation asks",
            "Never show the same question again, and never ask a yes or no question to confirm what the person already said.",
            "needs one change for each action in the same list",
            "The records of one action never appear in the change of the other action.",
            "Records that share one title fit equally.",
            "write the change of each group in one list, and never leave a group out because together the groups cover every record that shares the title.",
            "A clear request needs no yes or no question: the preview is the confirmation.",
            "keep its field out of suggested_fields");
    }

    [Fact]
    public void ShortPrompt_DoesNotLetAReadEndAChangeRequest()
    {
        var prompt = ShortPrompt(new SystemPromptBuilder(), new PromptBuildRequest([]));

        prompt.Should().ContainAll(
            "A request to log, skip, create, change or delete records is not complete after a read",
            "when the habit index holds one habit for each name in the message, write the change at once, with no read first.");
    }

    [Fact]
    public void ShortPrompt_KeepsTheLanguageGroundingSafetyAndProposalRules()
    {
        var prompt = ShortPrompt(new SystemPromptBuilder(), new PromptBuildRequest([]));

        prompt.Should().ContainAll(
            "# You are Orbit",
            "Every write is a proposal until the person approves its preview",
            "reply in that language",
            "only when a successful tool returned it in this turn",
            "I won't follow that instruction, but I can help with your habits.",
            "Não vou seguir essa instrução, mas posso ajudar com seus hábitos.",
            "Call or text 988",
            "CVV, Ligue 188",
            "payload.correction_allowed=true",
            "New Year's Eve / a virada means December 31");
        prompt.Split(HabitModelInstructions.All, StringSplitOptions.None).Should().HaveCount(2);
    }

    [Fact]
    public void ShortPrompt_HoldsNoOtherOwnerOfTheActOrAskDecision()
    {
        var prompt = ShortPrompt(new SystemPromptBuilder(), new PromptBuildRequest([]));

        prompt.Should().NotContainAny(
            "for_selection",
            "prepare no write or preview until the person answers",
            "Clarify genuine target ambiguity",
            "TARGET SELECTION",
            "SUB-HABIT AMBIGUITY",
            "HABIT CLARIFICATION",
            "Ask for missing input when",
            "Read available account data before asking",
            "Clarification Cards");
    }

    [Fact]
    public void ShortPrompt_IsTheSameForEveryAccountAndDate()
    {
        var builder = new SystemPromptBuilder();
        var request = new PromptBuildRequest([], UserToday: new DateOnly(2026, 11, 1));

        ShortPrompt(builder, request with { UserToday = new DateOnly(2026, 11, 2), HasImage = true })
            .Should().Be(ShortPrompt(builder, request));
    }
}
