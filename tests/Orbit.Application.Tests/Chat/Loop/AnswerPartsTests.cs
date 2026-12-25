using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Loop;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat.Loop;

public class AnswerPartsTests
{
    private readonly IIssuedAiBlockStore _store = Substitute.For<IIssuedAiBlockStore>();
    private readonly LoopTurn _turn = new(new ShortIds());
    private readonly Habit _read = LoopAccount.Daily("Read");
    private readonly Habit _late = LoopAccount.Task("Rent", new(2026, 10, 10));
    private readonly Goal _goal = Goal.Create(LoopAccount.Person, "Books", 20, "books").Value;

    private Task<BuiltAnswer> Build(string answer) => new AnswerParts(LoopAccount.Of([_read, _late], [_goal], overdue: [_late], done: [_read]), _turn, _store,
        NullLogger.Instance).BuildAsync(LoopAccount.Person, answer, CancellationToken.None);

    private static string Block(string json) => $"```orbit\n{json}\n```";

    private async Task<T> Only<T>(string json) where T : class =>
        (await Build(Block(json))).Parts.Should().ContainSingle().Which.Should().BeOfType<ChatBlockPart>().Which.Block.Should().BeOfType<T>().Subject;

    [Fact]
    public async Task Habits_ShowTheRowsOfTheAccountInTheOrderOfTheModel()
    {
        var card = await Only<HabitListCard>($$"""{"block":"habits","ids":["{{_turn.Ids.Of(_late.Id)}}","{{_read.Id}}","{{_turn.Ids.Of(_late.Id)}}"]}""");

        card.Items.Select(item => (item.Title, item.Status)).Should().Equal(("Rent", "overdue"), ("Read", "done"));
    }

    [Fact]
    public async Task Habits_ThatTheAccountDoesNotHold_AreNotShown()
    {
        var foreign = LoopAccount.Daily("Secret");

        (await Build(Block($$"""{"block":"habits","ids":["{{foreign.Id}}","{{_turn.Ids.Of(foreign.Id)}}"]}"""))).Parts.Should().BeEmpty();
        (await Only<HabitListCard>($$"""{"block":"habits","ids":["{{foreign.Id}}","{{_read.Id}}"]}""")).Items.Should().ContainSingle().Which.Title.Should().Be("Read");
    }

    [Fact]
    public async Task Goals_ShowTheRowsOfTheAccount() =>
        (await Only<GoalListCard>($$"""{"block":"goals","ids":["{{_turn.Ids.Of(_goal.Id)}}"]}""")).Items.Should().ContainSingle().Which.Title.Should().Be("Books");

    [Fact]
    public async Task Chart_KeepsThePointsWithANumber()
    {
        var chart = await Only<ChartCard>("""{"block":"chart","kind":"line","title":"Pages\nread","unit":"pages","points":[{"label":"Mon","value":1.5},{"label":"Tue","value":"2"},{"label":"Wed"},{"label":"Thu","value":-4}]}""");

        chart.Should().BeEquivalentTo(new ChartCard("line", "Pages read", "pages", [new("Mon", 1.5m), new("Thu", -4)]));
    }

    [Theory]
    [InlineData("donut", 3, "donut")]
    [InlineData("donut", -3, "bar")]
    [InlineData("radar", 3, "bar")]
    [InlineData("line", -3, "line")]
    public async Task Chart_AKindThatCannotShowThePoints_BecomesABar(string asked, int value, string expected) =>
        (await Only<ChartCard>($$"""{"block":"chart","kind":"{{asked}}","title":"T","points":[{"label":"A","value":1},{"label":"B","value":{{value}}}]}""")).Kind.Should().Be(expected);

    [Theory]
    [InlineData("""{"block":"chart","title":"T","points":[{"label":"A","value":1}]}""")]
    [InlineData("""{"block":"chart","title":"T","points":"none"}""")]
    [InlineData("""{"block":"chart","title":"T"}""")]
    [InlineData("""{"block":"chart","title":"T","points":[{"label":"A","value":1},{"label":"B","value":1e40}]}""")]
    [InlineData("""{"block":"habits","ids":["1a2b3c4d",""")]
    [InlineData("""{"block":"goals","ids":["ffffffff"]}""")]
    [InlineData("""{"block":"card","id":"card9"}""")]
    [InlineData("""{"block":"hologram"}""")]
    [InlineData("""{"block":7}""")]
    [InlineData("""{"block":"question","questions":[{"options":["A","B"]}]}""")]
    public async Task ABlockThatCannotBeShown_LeavesTheWords(string json) =>
        (await Build("Before.\n" + Block(json))).Parts.Should().ContainSingle().Which.Should().Be(new ChatTextPart("Before."));

    [Fact]
    public async Task Card_ShowsTheCardOfAToolResult()
    {
        var card = new ChartCard("bar", "From a tool", null, [new("A", 1), new("B", 2)]);
        var id = _turn.AddCard(new QueryReadBlock("chart", card, null!));

        (await Only<ChartCard>($$"""{"block":"card","id":"{{id}}"}""")).Should().BeSameAs(card);
    }

    [Fact]
    public async Task Question_IsKeptInTheStoreAndShownWithItsId()
    {
        var shown = await Only<AiQuestionBlock>("""{"block":"question","questions":[{"prompt":"When?","options":["Morning","Evening","Morning"]},{"prompt":"Which days?","options":["Mon","Tue"],"multiple":true}]}""");

        shown.Questions.Select(question => (question.Id, question.Type, question.Prompt)).Should().Equal(("q1", "singleChoice", "When?"), ("q2", "multipleChoice", "Which days?"));
        shown.Questions[0].Options!.Select(option => option.Label).Should().Equal("Morning", "Evening");
        shown.Questions.Should().OnlyContain(question => question.AllowFreeText);
        await _store.Received(1).AddAsync(Arg.Is<IssuedAiBlock>(block => block.Id == shown.BlockId && block.UserId == LoopAccount.Person), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Question_WithNothingToTap_ShowsAsWordsBesideTheOthers()
    {
        (await Build(Block("""{"block":"question","questions":[{"prompt":"One?","options":["Only"]}]}"""))).Parts.Should().Equal(new ChatTextPart("One?"));

        var parts = (await Build(Block("""{"block":"question","questions":[{"prompt":"What is the name?"},{"prompt":"When?","options":["Morning","Evening"]}]}"""))).Parts;

        parts.Should().HaveCount(2);
        parts[0].Should().Be(new ChatTextPart("What is the name?"));
        parts[1].Should().BeOfType<ChatBlockPart>().Which.Block.Should().BeOfType<AiQuestionBlock>().Which.Questions.Should().ContainSingle().Which.Prompt.Should().Be("When?");
    }

    [Fact]
    public async Task Next_GivesAtMostTwoMessagesThatFitOnAButton()
    {
        var answer = await Build("Done.\n" + Block("""{"block":"next","messages":["This message is much too long for a button on a phone","One",3,"Two","Three"]}"""));

        answer.Next.Should().Equal("One", "Two");
        answer.Parts.Should().Equal(new ChatTextPart("Done."));
        (await Build(Block("""{"block":"next","messages":[]}"""))).Next.Should().BeNull();
    }

    [Fact]
    public async Task ALongerShortIdInTheWords_IsTakenOutToo()
    {
        _turn.Ids.Of(Guid.Parse("1a2b3c4d-0000-4000-8000-000000000001"));
        var id = _turn.Ids.Of(Guid.Parse("1a2b3c4d-ffff-4000-8000-000000000002"));

        (await Build($"Read [{id}] waits.")).Parts.Should().Equal(new ChatTextPart("Read waits."));
    }

    [Fact]
    public async Task AnIdInTheWords_IsTakenOutAndOtherWordsStay()
    {
        var id = _turn.Ids.Of(_read.Id);

        var answer = await Build($"Read [{id}] and Rent (`{id}`) wait. The code [deadbeef] stays.");

        answer.Parts.Should().Equal(new ChatTextPart("Read and Rent wait. The code [deadbeef] stays."));
    }
}
