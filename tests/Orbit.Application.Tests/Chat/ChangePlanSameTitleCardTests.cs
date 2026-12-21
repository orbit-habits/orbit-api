using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The card that asks which records of a same-title set the person means binds one option to each record of the set
/// (thomasluizon/orbit-tickets#2960): the recorded ask calls of owner-water-request listed 2 of 6 records, or none.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    [Theory]
    [InlineData("en", 2)]
    [InlineData("pt-BR", 2)]
    [InlineData("en", 0)]
    [InlineData("pt-BR", 0)]
    [InlineData("en", 4)]
    public async Task ChangePlanSameTitleCard_BindsEachOfTheSixRecordsWhateverAboutHolds(string language, int listed)
    {
        var run = await RunAboutAskAsync(6, language, ["choice", "question"], (children, _) => children.Take(listed));

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        var definition = run.Issued.Should().ContainSingle().Subject.ReadDefinition();
        definition.Form.Should().Be(AiBlockKinds.Question);
        definition.Questions![0].Options!.Select(option => option.Id).Should()
            .BeEquivalentTo(run.Children.Select(child => child.Id.ToString()));
    }

    [Fact]
    public async Task ChangePlanSameTitleCard_ASetBeyondTheCardOfTheClientStaysAsListed()
    {
        var run = await RunAboutAskAsync(6, "en", ["choice"], (children, _) => children[..2]);

        run.Result.IsSuccess.Should().BeTrue(run.Result.Error);
        run.Issued.Should().ContainSingle().Subject.ReadDefinition().Options.Select(option => option.Id).Should()
            .BeEquivalentTo(run.Children[..2].Select(child => child.Id.ToString()));
    }
}
