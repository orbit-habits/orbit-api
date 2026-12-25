using FluentAssertions;
using Orbit.Application.Chat.Loop;

namespace Orbit.Application.Tests.Chat.Loop;

public class AnswerStreamTests
{
    private const string Block = "```orbit\n{\"block\":\"habits\",\"ids\":[]}\n```";
    private readonly List<string> _shown = [];
    private readonly AnswerStream _stream;

    public AnswerStreamTests() => _stream = new(
        words => { _shown.Add(words); return Task.CompletedTask; },
        block => { _shown.Add("[" + block.GetProperty("block").GetString() + "]"); return Task.CompletedTask; },
        () => { _shown.Clear(); return Task.CompletedTask; });

    private string Screen => string.Concat(_shown);

    [Fact]
    public async Task PlainWords_AreSentAtOnce()
    {
        await _stream.WriteAsync("Hello ");
        _shown.Should().Equal("Hello ");
        await _stream.WriteAsync("Ana.");
        _shown.Should().Equal("Hello ", "Ana.");
        _stream.Started.Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(50)]
    [InlineData(500)]
    public async Task ABlockInPiecesOfAnySize_NeverShowsItsJson(int size)
    {
        foreach (var piece in ("Your list:\n" + Block + "\nThat is all. Use `read` for more.").Chunk(size))
        {
            await _stream.WriteAsync(new string(piece));
            Screen.Should().NotContain("```").And.NotContain("\"block\"");
        }
        await _stream.EndRoundAsync();

        Screen.Should().Be("Your list:\n[habits]\nThat is all. Use `read` for more.\n\n");
    }

    [Fact]
    public async Task ABlock_IsShownOnlyWhenItsTextIsComplete()
    {
        await _stream.WriteAsync(Block[..^3]);
        _shown.Should().BeEmpty();
        await _stream.WriteAsync("```");
        _shown.Should().Equal("[habits]");
    }

    [Fact]
    public async Task ACodeBlockOfAnotherLanguage_IsWords()
    {
        await _stream.WriteAsync("```json\n{}\n```");
        await _stream.EndRoundAsync();
        Screen.Should().StartWith("```json\n{}\n```");
    }

    [Fact]
    public async Task ABlockThatIsNotValid_IsNotShown()
    {
        await _stream.WriteAsync("A\n```orbit\n{\"block\":\n```\nB");
        await _stream.EndRoundAsync();
        Screen.Should().Be("A\n\nB\n\n");
    }

    [Fact]
    public async Task ABlockWithNoEnd_IsNotShownAndTheNextRoundStartsClean()
    {
        await _stream.WriteAsync("A ```orbit\n{\"block\":\"habits\"");
        await _stream.EndRoundAsync();
        await _stream.WriteAsync("B");
        Screen.Should().Be("A \n\nB");
    }

    [Fact]
    public async Task AMarkThatNeverBecomesABlock_ReachesThePersonAtTheEndOfTheRound()
    {
        await _stream.WriteAsync("A ```or");
        Screen.Should().Be("A ");
        await _stream.EndRoundAsync();
        Screen.Should().Be("A ```or\n\n");
    }

    [Fact]
    public async Task ARoundWithNoWords_SendsNothing()
    {
        await _stream.EndRoundAsync();
        _shown.Should().BeEmpty();
        _stream.Started.Should().BeFalse();
    }

    [Fact]
    public async Task ARestart_TakesBackTheWordsAndTheBlockOfTheRound()
    {
        await _stream.WriteAsync("Wrong " + Block + " start ```or");
        await _stream.RestartRoundAsync();
        _shown.Should().BeEmpty();
        _stream.Started.Should().BeFalse();
        await _stream.WriteAsync("Right.");
        Screen.Should().Be("Right.");
    }

    [Fact]
    public async Task ARestartInALaterRound_KeepsTheEarlierRoundsOneTime()
    {
        await _stream.WriteAsync("First. " + Block);
        await _stream.EndRoundAsync();
        await _stream.WriteAsync("Half a sec");
        await _stream.RestartRoundAsync();
        await _stream.WriteAsync("Second");
        await _stream.RestartRoundAsync();
        await _stream.WriteAsync("Second.");

        Screen.Should().Be("First. [habits]\n\nSecond.");
        _stream.Started.Should().BeTrue();
    }

    [Fact]
    public async Task ARestartInsideABlock_ReadsTheNextWordsAsWords()
    {
        await _stream.WriteAsync("```orbit\n{\"block\":");
        await _stream.RestartRoundAsync();
        await _stream.WriteAsync("Hello.");
        Screen.Should().Be("Hello.");
    }
}
