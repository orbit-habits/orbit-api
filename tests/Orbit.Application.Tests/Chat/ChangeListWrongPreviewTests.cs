using System.Text.Json;
using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Application.Tests.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>The 3 failed owner-water attempts on api fa8c31f8f (thomasluizon/orbit-tickets#2879).</summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private static AiResponse RefusedRecordsAsk(Habit[] children, string question, string input = "record_selection") => new()
    {
        ToolCalls = [new AiToolCall("ask", Guid.NewGuid().ToString(), JsonSerializer.SerializeToElement(new
        {
            form = "choice", missing_input = input, question, about = new[] { children[0].Id.ToString() }
        }))]
    };

    private static (string, string, object) ItemsRename(Habit[] records, int[]? places = null) =>
        ("rename", "bulk_update_habits", new
        {
            request_actions = new[] { "delete", "edit" },
            same_title_places = places,
            items = records.Select(record => new { habit_id = record.Id, updates = new { title = RenameTitle }, tag_ids = Array.Empty<Guid>() })
        });

    [Theory]
    [InlineData("pt-BR", "Quais 2 você quer excluir?", "Quais 2 você quer excluir?")]
    [InlineData("en", "", "Which “Water - 710ml” habits should I delete?")]
    public async Task WrongPreview_RefusedAsksThatEndTheTurnGetOneRecordsCard(string language, string asked, string shown)
    {
        var run = await RunChangeListAsync(language, children => RefusedRecordsAsk(children, asked),
            children => [RefusedRecordsAsk(children, asked), RefusedRecordsAsk(children, asked), new()]);

        run.ToolResults.SelectMany(round => round).Select(result => result.Error).Should().Equal(Enumerable.Repeat("ask_invalid_arguments", 3));
        run.Result.Value.PendingOperations.Should().BeNullOrEmpty();
        var card = run.Result.Value.Parts!.OfType<ChatBlockPart>().Should().ContainSingle().Subject;
        var question = card.Block.Should().BeOfType<AiQuestionBlock>().Subject.Questions.Should().ContainSingle().Subject;
        question.Prompt.Should().Be(shown);
        question.Options!.Select(option => option.Id).Should().Equal(run.Children.Select(child => child.Id.ToString()));
    }

    [Fact]
    public async Task WrongPreview_ARefusedAskThatSetsUpANewHabitGetsNoRecordsCard()
    {
        var run = await RunChangeListAsync("en", children => RefusedRecordsAsk(children, "When?", "habit_setup"),
            _ => [new() { TextMessage = "When should it repeat?" }]);

        run.Result.Value.Parts!.OfType<ChatBlockPart>().Should().BeEmpty();
    }

    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public async Task WrongPreview_AnEmptyTagListOnHabitsWithNoTagIsNoFieldOfTheUpdate(string language)
    {
        var run = await RunChangeListAsync(language,
            children => ChangeList(null, true, DeleteChange("delete", children[4..]), ItemsRename(children[..4])), _ => [Text(language)]);

        var items = run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items!;
        items.SelectMany(item => item.Fields).Select(field => field.Field).Should()
            .BeEquivalentTo("delete", "delete", "title", "title", "title", "title");
    }

    [Theory]
    [InlineData("pt-BR", "4 primeiros")]
    [InlineData("en", "keep the first four")]
    public async Task WrongPreview_TheAnsweredEndOfTheListTakesTheChangeOfThatSize(string language, string answer)
    {
        var run = await RunChangeListAsync(language,
            children => ChangeList(null, true,
                ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete", "edit" }, same_title_places = new[] { 1, 2 }, delete_counts = OwnCount(children[..2]) }),
                ItemsRename(children[2..], [3, 4, 5, 6])),
            _ => [Text(language)], history: WaterExchange(language == "pt-BR").Take(2).ToList(), message: answer);

        ShouldHoldTheWholeSplit(run);
    }

    /// <summary>
    /// The model deletes the wrong end alone, the list is refused for the missing rename, and the rename of the rest comes alone.
    /// The kept delete joins it, and the end that the person named decides both.
    /// </summary>
    [Theory]
    [InlineData("pt-BR", 2, "4 primeiros")]
    [InlineData("en", 2, "keep the first four")]
    [InlineData("en", 4, "I told you already: keep the first 4, so delete the last 2")]
    [InlineData("pt-BR", 4, "isso eu ja respondi, os 4 primeiros ficam e os 2 ultimos saem")]
    public async Task WrongPreview_TheAnsweredEndAlsoDecidesASplitThatAKeptDeleteCompletes(string language, int messages, string answer)
    {
        var run = await RunChangeListAsync(language,
            children => ChangeList(null, true,
                ("delete", "bulk_delete_habits", new { request_actions = new[] { "delete", "edit" }, same_title_places = new[] { 1, 2 }, delete_counts = OwnCount(children[..2]) })),
            children => [ChangeList(null, true, ItemsRename(children[2..], [3, 4, 5, 6])), Text(language)],
            history: WaterExchange(language == "pt-BR").Take(messages).ToList(), message: answer);

        CodesOf(run.ToolResults[0]).Should().Equal(ChangeListCompiler.ActionMissing);
        ShouldHoldTheWholeSplit(run);
    }

    [Fact]
    public async Task WrongPreview_ACardAnswerKeepsItsRecordsAfterATypedEnd()
    {
        _unitOfWork.PassThroughTransactions<Result<PreparedAiBlockAnswer>>();
        AiBlockAnswer Answer(Habit[] children)
        {
            var block = IssuedAiBlock.Create(UserId, new(AiBlockKinds.Question, string.Empty, [], [],
                Questions: [new AiQuestion("record", "multipleChoice", "Quais 2 você quer excluir?",
                    [.. children.Select(child => new AiQuestionOption(child.Id.ToString(), child.Title))], false)]));
            _blockStore.GetAsync(block.Id, UserId, Arg.Any<CancellationToken>()).Returns(block);
            _blockStore.MarkAnsweredAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
                .Returns(call => { block.MarkAnswered(call.ArgAt<DateTime>(2)); return true; });
            _blockStore.CheckpointAnswerAsync(block.Id, UserId, Arg.Any<DateTime>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
            return new(block.Id, [], Answers: [new("record", [.. children[..2].Select(child => child.Id.ToString())])]);
        }
        AiResponse Chosen(Habit[] children) => ChangeList(null, true, DeleteChange("delete", children[..2]), ItemsRename(children[2..]));

        var run = await RunChangeListAsync("pt-BR", Chosen, children => [Chosen(children), Text("pt-BR")],
            history: WaterExchange(true), message: "Answer", blockAnswer: Answer);

        var items = run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items!;
        items.Where(item => item.Fields.Any(field => field.Field == "delete")).Select(item => item.EntityId)
            .Should().BeEquivalentTo(run.Children[..2].Select(child => child.Id));
    }

    [Fact]
    public async Task WrongPreview_AnEmptyTagListOnAHabitWithAUniqueTitleIsNoFieldOfTheUpdate()
    {
        var run = await RunChangeListAsync("en",
            children => ChangeList(null, true, ("rename", "bulk_update_habits", new
            {
                items = new[] { new { habit_id = children[0].ParentHabitId, updates = new { title = "Hydration" }, tag_ids = Array.Empty<Guid>() } }
            })),
            _ => [Text("en")], message: "rename Water to Hydration");

        var items = run.Result.Value.PendingOperations.Should().ContainSingle().Subject.Items!;
        items.Should().ContainSingle().Subject.Fields.Select(field => field.Field).Should().Equal("title");
    }

    [Theory]
    [InlineData("os 2 últimos", "4,5")]
    [InlineData("isso, apaga os dois primeiros", "0,1")]
    [InlineData("keep the last four", "0,1")]
    [InlineData("keep the first 2", "2,3")]
    [InlineData("i already said keep the first 4", "2,3")]
    [InlineData("i said keep the first 4, that means delete the last 2", "4,5")]
    [InlineData("os 2 primeiros vc apaga, os 4 ultimos vc renomeia", "0,1")]
    [InlineData("keep the first 3 and delete the last 2", "2,3")]
    [InlineData("keep the first 4 and rename the first 2", "2,3")]
    public void WrongPreview_OnlyAnEndWhoseSizeFitsMovesTheRecords(string answer, string deleted)
    {
        Habit[] group = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Walk"))];
        ProposedChange Change(string kind, Habit[] records) => new(kind, kind, JsonSerializer.SerializeToElement(
            new { filter = new { habit_ids = records.Select(record => record.Id) } }));

        var changes = AnsweredListEnd.Apply(
            [Change("bulk_delete_habits", group[2..4]), Change("bulk_update_habits", [.. group[..2], .. group[4..]])], [group], answer);

        ChangeListCompiler.RecordIds(changes[0].Arguments).Should()
            .BeEquivalentTo(deleted.Split(',').Select(place => group[int.Parse(place)].Id));
    }

    [Theory]
    [InlineData("dos meus Water - 710ml, exclui 2 e muda o nome dos outros 4 pra Water - 1.18L", 6)]
    [InlineData("tira dois e bota Water - 1.18L nos outros quatro", 6)]
    [InlineData("remove 2 and rename the remaining 4 to Water - 1.18L", 6)]
    [InlineData("delete two and rename the others", 6)]
    [InlineData("apaga 2 e renomeia outros 3", 5)]
    [InlineData("apaga 2 e renomeia 3", 5)]
    [InlineData("delete two of them, one every other day", 5)]
    [InlineData("again: delete the last 2 water 710ml habits and rename the first 4 to Water - 1.18L", 6)]
    [InlineData("os 2 ultimos vc apaga, os 4 primeiros vc renomeia pra Water - 1.18L", 6)]
    [InlineData("delete the last 2, keep the first 4 and rename three of them", 5)]
    [InlineData("apaga os 2 últimos, mantém os 4 primeiros", 5)]
    [InlineData("delete the first 2 and rename the last 4", 5)]
    [InlineData("delete the last 2 and rename the first 3", 5)]
    public void WrongPreview_AnEditOfTheOtherHabitsHoldsEachOneThatStays(string message, int changed)
    {
        Habit[] group = [.. Enumerable.Range(0, 6).Select(_ => CreateHabit("Water - 710ml"))];
        var removal = new ProposedChange("delete", "bulk_delete_habits", JsonSerializer.SerializeToElement(new { habit_ids = group[4..].Select(habit => habit.Id) }));
        var edit = new ProposedChange("edit", "bulk_update_habits", JsonSerializer.SerializeToElement(
            new { items = group[..3].Select(habit => new { habit_id = habit.Id, updates = new { title = "Water - 1.18L" } }) }));

        var changes = OtherMembers.Apply([removal, edit], [group], [message]);

        changes.SelectMany(change => ChangeListCompiler.RecordIds(change.Arguments)).Should().OnlyHaveUniqueItems().And.HaveCount(changed);
        changes[1].Arguments.GetProperty("items").EnumerateArray()
            .Should().OnlyContain(item => item.GetProperty("updates").GetProperty("title").GetString() == "Water - 1.18L");
    }

    [Fact]
    public void WrongPreview_AnEditWithDifferentValuesStaysAsTheModelWroteIt()
    {
        Habit[] group = [.. Enumerable.Range(0, 4).Select(_ => CreateHabit("Water"))];
        var removal = new ProposedChange("delete", "bulk_delete_habits", JsonSerializer.SerializeToElement(new { habit_ids = new[] { group[0].Id } }));
        var edit = new ProposedChange("edit", "bulk_update_habits", JsonSerializer.SerializeToElement(
            new { items = group[1..3].Select((habit, index) => new { habit_id = habit.Id, updates = new { title = $"Water {index}" } }) }));

        OtherMembers.Apply([removal, edit], [group], ["delete one and number the others"])[1].Should().BeSameAs(edit);
    }
}
