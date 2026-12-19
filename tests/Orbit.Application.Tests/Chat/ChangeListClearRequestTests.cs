using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Tools;
using Orbit.Application.Chat.Tools.Implementations;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Chat;

/// <summary>
/// The text that tells the model to write a clear create or rename request with no question
/// (thomasluizon/orbit-tickets#2896). The <c>ask</c> declaration and the short prompt hold the same rule.
/// </summary>
public class ChangeListClearRequestTests
{
    private const string Rule = "A create or rename request that names what to create or rename is complete: write the change with no question.";

    private static string AskDescription()
    {
        var ask = Substitute.For<IAiTool>();
        ask.Name.Returns("ask");
        return ChangePlanToolDescriptions.For(ask, "Ask for missing input.");
    }

    private static string AboutDescription()
    {
        var schema = JsonSerializer.SerializeToElement(new AskTool(null!, null!, null!, null!).GetChangePlanParameterSchema());
        return schema.GetProperty("properties").GetProperty("input").GetProperty("anyOf").EnumerateArray()
            .Select(form => form.GetProperty("properties"))
            .Single(fields => fields.TryGetProperty(AskTool.AboutArgument, out _))
            .GetProperty(AskTool.AboutArgument).GetProperty("description").GetString()!;
    }

    private static string ShortPrompt() =>
        new SystemPromptBuilder().BuildStatic(new PromptBuildRequest([], ChangePlan: true));

    [Fact]
    public void AskDeclaration_AndShortPrompt_HoldTheSameClearRequestRule()
    {
        ChangeDeclarations.ClearRequestRule.Should().StartWith(Rule);
        AskDescription().Should().Contain(ChangeDeclarations.ClearRequestRule);
        ShortPrompt().Should().Contain(ChangeDeclarations.ClearRequestRule);
    }

    [Theory]
    [InlineData("A new habit needs only its title")]
    [InlineData("the preview is a proposal that the person can edit or reject")]
    [InlineData("never ask which existing habit it means, and never change another habit for it")]
    [InlineData("a title that two or more records share")]
    [InlineData("two or more parents that fit a new habit")]
    [InlineData("a missing_field error")]
    public void ClearRequestRule_NamesWhatItSettlesAndWhatStillNeedsAQuestion(string part) =>
        ChangeDeclarations.ClearRequestRule.Should().Contain(part);

    [Fact]
    public void AboutArgument_HoldsOnlyHabitsThatTheRequestNames()
    {
        AboutDescription().Should().ContainAll(
            "Each one matches words of the request: never list a habit only because the account holds it.",
            "A new activity, and a rename that names one habit by its title, have no candidate: write the change.",
            "two or more existing habits fit that parent");
    }
}
