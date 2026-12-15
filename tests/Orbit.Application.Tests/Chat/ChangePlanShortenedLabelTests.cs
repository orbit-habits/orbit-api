using System.Text.Json;
using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Models;
using Orbit.Domain.Entities;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Services;

namespace Orbit.Application.Tests.Commands.Chat;

/// <summary>
/// The class <c>shortened-label-title-match</c> (thomasluizon/orbit-tickets#2749). A recorded record card shows each title
/// cut to the cap of its form, and its option ids are not habit ids. A typed answer to it must still tie to the set of
/// that title, whatever the length of the title.
/// </summary>
public partial class ProcessUserChatCommandHandlerTests
{
    private const string ThirtyCharacterTitle = "Read twenty pages every single";
    private const string NinetyCharacterTitle = "Read twenty pages of a long book every single morning before work and after breakfast ok";

    [Theory]
    [InlineData("Read twenty pages", "Read twenty pages", false)]
    [InlineData(ThirtyCharacterTitle, "Read twenty pages e…", false)]
    [InlineData(NinetyCharacterTitle, "Read twenty pages of a long book every single morning before work and after bre…", true)]
    public async Task ChangePlanShortenedLabel_ATypedAnswerToTheCardOfALongTitleNeedsNoQuestionAgain(
        string title, string label, bool questionForm)
    {
        Habit[] books = [CreateHabit(title), CreateHabit(title)];
        var history = RecordedRecordCard(label, questionForm);
        var run = await ReplayTurnAsync("The second one in the list", "en", books, [[LogCall(books[1..])]], history);

        run.Held.Select(request => request.OperationId).Should().Equal("bulk_log_habits");
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Read twenty pages", "Read twenty pages", false)]
    [InlineData(ThirtyCharacterTitle, "Read twenty pages e…", false)]
    [InlineData(NinetyCharacterTitle, "Read twenty pages of a long book every single morning before work and after bre…", true)]
    public async Task ChangePlanShortenedLabel_ATypedPlaceOfTheCardTiesToItsSetWhateverTheTitleLength(
        string title, string label, bool questionForm)
    {
        Habit[] books = [CreateHabit(title), CreateHabit(title)];
        var history = RecordedRecordCard(label, questionForm);
        var run = await ReplayTurnAsync("The second one in the list", "en", books, [[LogCall(books[..1])]], history);

        run.Held.Should().BeEmpty("the person chose the second record and the change names the first");
        run.ToolResults.SelectMany(round => round).Where(result => !result.Success).SelectMany(ErrorsOf).Should().ContainSingle()
            .Which.Code.Should().Be(ChangeListCompiler.AnsweredRecord);
    }

    [Fact]
    public void ChangePlanShortenedLabel_APersonTextThatNamesASiblingTitleDoesNotMentionTheTitle()
    {
        HabitNameMatcher.MentionsTitle("Drink water in the evening", "Drink water in the morning").Should().BeFalse();
        HabitNameMatcher.MentionsTitle("drink water in the morning", "Drink water in the morning").Should().BeTrue();
    }

    [Theory]
    [InlineData("Which one? Drink water in the …", true)]
    [InlineData("Which one? Read twenty pages e…", false)]
    [InlineData("drink water in the", false)]
    public void ChangePlanShortenedLabel_ACutLabelNamesOnlyItsOwnTitle(string text, bool mentions) =>
        CardLabel.Mentions(text, "Drink water in the morning").Should().Be(mentions);

    /// <summary>
    /// The last assistant turn of a recorded record card. Its option ids are not habit ids, so only the label text links the
    /// card to the records. The question never names the title.
    /// </summary>
    private static List<ChatHistoryMessage> RecordedRecordCard(string label, bool questionForm)
    {
        var expires = DateTime.UtcNow.AddHours(1);
        ChatBlockPart part = questionForm
            ? new(AiBlockKinds.Question, new AiQuestionBlock(Guid.NewGuid(),
                [new AiQuestion("record", "singleChoice", "Which one?",
                    [new AiQuestionOption("first", $"{label} (1 of 2)"), new AiQuestionOption("second", $"{label} (2 of 2)")], false)], expires))
            : new(AiBlockKinds.Choice, new AiChoiceBlock(Guid.NewGuid(), "Which one?",
                [new("first", label), new("second", label)], false, false, expires));
        var responseJson = JsonSerializer.Serialize(new ChatResponse(string.Empty, [], Parts: [part]), ChatStreamEvent.SerializerOptions);
        var context = ConversationTurnRecorder.BuildModelContext(string.Empty, responseJson, "[]", "[]");
        return [new("user", "Log it."), ConversationTurnRecorder.AssistantHistory(string.Empty, responseJson, context)];
    }
}
