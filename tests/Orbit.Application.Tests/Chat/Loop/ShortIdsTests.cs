using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat.Loop;

namespace Orbit.Application.Tests.Chat.Loop;

public class ShortIdsTests
{
    private static readonly Guid Read = Guid.Parse("1a2b3c4d-0000-4000-8000-000000000001");
    private static readonly Guid Run = Guid.Parse("9f8e7d6c-0000-4000-8000-000000000002");
    private readonly ShortIds _ids = new();

    private string Restore(string json) => _ids.Restore(JsonSerializer.Deserialize<JsonElement>(json)).GetRawText();

    [Fact]
    public void Of_GivesTheFirstEightCharactersAndFindGivesTheIdBack()
    {
        _ids.Of(Read).Should().Be("1a2b3c4d");
        _ids.Find("1a2b3c4d").Should().Be(Read);
        _ids.Find("1A2B3C4D").Should().Be(Read);
        _ids.Knows("1a2b3c4d").Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("9f8e7d6c")]
    [InlineData("Read")]
    public void Find_AnIdThatWasNeverShown_GivesNothing(string? id)
    {
        _ids.Of(Read);
        _ids.Find(id).Should().BeNull();
    }

    [Fact]
    public void Find_AFullId_GivesTheId() => _ids.Find(Run.ToString()).Should().Be(Run);

    [Fact]
    public void Shorten_ReplacesEachFullIdAndLearnsIt()
    {
        _ids.Shorten($"{{\"id\":\"{Read}\",\"parent\":\"{Run.ToString().ToUpperInvariant()}\",\"title\":\"Read 1a2b\"}}")
            .Should().Be("{\"id\":\"1a2b3c4d\",\"parent\":\"9f8e7d6c\",\"title\":\"Read 1a2b\"}");
        _ids.Find("9f8e7d6c").Should().Be(Run);
    }

    [Fact]
    public void Restore_WritesTheFullIdAtEachDepth()
    {
        _ids.Of(Read);
        _ids.Of(Run);

        Restore("""{"habit_id":"1a2b3c4d","items":[{"habit_id":"9f8e7d6c","goals":["1a2b3c4d","9f8e7d6c"]}]}""")
            .Should().Be($$"""{"habit_id":"{{Read}}","items":[{"habit_id":"{{Run}}","goals":["{{Read}}","{{Run}}"]}]}""");
    }

    [Theory]
    [InlineData("""{"title":"Read 1a2b3c4d","count":12345678,"done":true,"note":null}""")]
    [InlineData("""{"habit_id":"ffffffff"}""")]
    [InlineData("{}")]
    public void Restore_ChangesNothingElse(string json)
    {
        _ids.Of(Read);
        Restore(json).Should().Be(json);
    }

    [Fact]
    public void TwoIdsWithTheSameStart_EachKeepsAShortNameOfItsOwn()
    {
        var other = Guid.Parse("1a2b3c4d-ffff-4000-8000-000000000003");
        var third = Guid.Parse("1a2b3c4d-ffff-4111-8000-000000000004");

        Guid[] all = [Read, other, third];
        string[] names = [.. all.Select(_ids.Of)];

        names.Should().Equal("1a2b3c4d", "1a2b3c4d-ffff", "1a2b3c4d-ffff-4111");
        names.Select(_ids.Find).Should().Equal(all.Cast<Guid?>());
        all.Select(_ids.Of).Should().Equal(names, "a name does not change when the ID comes again");
        Restore("""{"habit_id":"1a2b3c4d-ffff"}""").Should().Be($$"""{"habit_id":"{{other}}"}""");
    }
}
