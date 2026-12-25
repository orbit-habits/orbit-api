using FluentAssertions;
using Orbit.Application.Chat.Loop;

namespace Orbit.Application.Tests.Chat.Loop;

public class AnswerTextTests
{
    private static string[] Shape(string answer) => [.. AnswerText.Split(answer)
        .Select(piece => piece.Block is { } block ? "block:" + block.GetProperty("block").GetString() : piece.Words is { } words ? "words:" + words : "unreadable")];

    public static TheoryData<string, string[]> Answers => new()
    {
        { "", [] },
        { "  \n ", [] },
        { "Hello.", ["words:Hello."] },
        { "Before.\n```orbit\n{\"block\":\"habits\",\"ids\":[]}\n```\nAfter.", ["words:Before.", "block:habits", "words:After."] },
        { "```orbit\n{\"block\":\"habits\"}\n```\n\n```orbit\n{\"block\":\"chart\"}\n```", ["block:habits", "block:chart"] },
        { "A list:\n```json\n{\"block\":\"goals\"}\n```", ["words:A list:", "block:goals"] },
        { "A list:\n```\n{\"block\":\"goals\"}\n```", ["words:A list:", "block:goals"] },
        { "```orbit\r\n{\"block\":\"goals\"}\n```", ["block:goals"] },
        { "  ```orbit\n  {\"block\":\"goals\"}\n  ```", ["block:goals"] },
        { "```orbit\n{\n  \"block\": \"next\",\n  \"messages\": [\"One\",],\n}\n```", ["block:next"] },
        { "The end is missing:\n```orbit\n{\"block\":\"card\",\"id\":\"card1\"}", ["words:The end is missing:", "block:card"] }
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public void Split_KeepsWordsAndBlocksInTheirOrder(string answer, string[] expected) => Shape(answer).Should().Equal(expected);

    [Theory]
    [InlineData("```json\n{\"title\":\"Read\"}\n```")]
    [InlineData("```csharp\nvar read = true;\n```")]
    [InlineData("Write `{\"block\":\"habits\"}` in one line.")]
    public void Split_TextThatIsNoBlock_StaysInTheWords(string answer) => Shape(answer).Should().Equal("words:" + answer);

    [Theory]
    [InlineData("```orbit\n{\"block\":\n```\nAfter.", "words:After.")]
    [InlineData("```orbit\n{\"kind\":\"habits\"}\n```\nAfter.", "words:After.")]
    [InlineData("```orbit\n{\"block\":\"habits\",\"ids\":[\"1a2b3c4d\",\"9f8e")]
    [InlineData("```orbit\n")]
    [InlineData("```orbit")]
    public void Split_ABlockThatCannotBeRead_IsNeverWords(string fence, params string[] after) =>
        Shape("Before.\n" + fence).Should().Equal(["words:Before.", "unreadable", .. after]);

    [Fact]
    public void Split_ACodeExampleBeforeABlock_DoesNotTakeTheBlock() =>
        Shape("```json\n{\"title\":\"Read\"}\n```\nNow:\n```orbit\n{\"block\":\"habits\"}\n```")
            .Should().Equal("words:```json\n{\"title\":\"Read\"}\n```\nNow:", "block:habits");
}
