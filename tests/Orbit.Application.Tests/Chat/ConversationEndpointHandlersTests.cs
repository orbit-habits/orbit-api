using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Application.Chat.Queries;
using Orbit.Application.Chat.Validators;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Tests.Chat;

public class ConversationEndpointHandlersTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latest_RequiresRecordingGate_AndScopesRequestToAccount(bool enabled)
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(enabled ? new[] { FeatureFlagKeys.AiConversationRecording } : []);
        store.GetLatestAsync(user, conversation, 9, 4, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation, [], null));
        var result = await new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), Substitute.For<IGenericRepository<User>>(), Substitute.For<IIssuedAiBlockStore>()).Handle(new(user, conversation, 9, 4), default);
        result.IsSuccess.Should().Be(enabled);
        if (enabled) await store.Received(1).GetLatestAsync(user, conversation, 9, 4, Arg.Any<CancellationToken>());
        else
        {
            result.ErrorCode.Should().Be(ConversationErrors.NotFoundCode);
            await store.DidNotReceiveWithAnyArgs().GetLatestAsync(default, default, default, default);
        }
    }

    [Fact]
    public async Task Latest_ShowsOnlyTheWordsOfAnOldStoredQuestionAnswer()
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var stored = "{\"form\":\"question\",\"blockId\":\"" + Guid.NewGuid() + "\",\"title\":\"Plan\",\"questions\":["
            + "{\"id\":\"yes\",\"type\":\"yesNo\",\"prompt\":\"Ready?\"},"
            + "{\"id\":\"when\",\"type\":\"singleChoice\",\"prompt\":\"When?\",\"options\":[{\"id\":\"a\",\"label\":\"Morning\"},{\"id\":\"b\",\"label\":\"Evening\"}]}],"
            + "\"answers\":[{\"questionId\":\"yes\",\"boolean\":true},{\"questionId\":\"when\",\"selectedIds\":[\"b\"]}]}";
        var turns = new[]
        {
            new ConversationDisplayTurn(Guid.NewGuid(), 1, "user", DateTime.UtcNow, stored, null, "[]", null),
            new ConversationDisplayTurn(Guid.NewGuid(), 2, "user", DateTime.UtcNow, "{\"form\":\"question\" broken", null, "[]", null),
            new ConversationDisplayTurn(Guid.NewGuid(), 3, "user", DateTime.UtcNow, "Plain text", null, "[]", null)
        };
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(new[] { FeatureFlagKeys.AiConversationRecording });
        store.GetLatestAsync(user, conversation, null, 40, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation, turns, null));
        var result = await new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), Substitute.For<IGenericRepository<User>>(), Substitute.For<IIssuedAiBlockStore>())
            .Handle(new(user, conversation, ClientContext: new(Locale: "pt-BR")), default);
        result.Value.Turns[0].Content.Should().Be("Sim e Evening");
        result.Value.Turns[1].Content.Should().Be("{\"form\":\"question\" broken");
        result.Value.Turns[2].Content.Should().Be("Plain text");
    }

    [Theory]
    [InlineData("pt-BR", "Sim", false)]
    [InlineData("en", "Yes", false)]
    [InlineData("en", "Sim", true)]
    public async Task Latest_ReadsTheYesNoLanguageOfAnOldAnswerFromTheClientThenTheProfile(string profile, string expected, bool clientIsPortuguese)
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var stored = "{\"form\":\"question\",\"questions\":[{\"id\":\"yes\",\"type\":\"yesNo\",\"prompt\":\"Ready?\"}],"
            + "\"answers\":[{\"questionId\":\"yes\",\"boolean\":true}]}";
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(new[] { FeatureFlagKeys.AiConversationRecording });
        store.GetLatestAsync(user, conversation, null, 40, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation,
            [new(Guid.NewGuid(), 1, "user", DateTime.UtcNow, stored, null, "[]", null)], null));
        var account = User.Create("Person", "history-language@example.com").Value;
        account.SetLanguage(profile);
        var users = Substitute.For<IGenericRepository<User>>();
        users.GetByIdAsync(user, Arg.Any<CancellationToken>()).Returns(account);
        var handler = new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), users, Substitute.For<IIssuedAiBlockStore>());
        var client = clientIsPortuguese ? new AgentClientContext(Locale: "pt-BR") : null;
        var result = await handler.Handle(new(user, conversation, ClientContext: client), default);
        result.Value.Turns[0].Content.Should().Be(expected);
    }

    [Theory]
    [InlineData("en", "Routine")]
    [InlineData("pt-BR", "Routine")]
    public async Task Latest_ShowsTheAnswerOfAQuestionCardAsThePersonSentIt(string locale, string expected)
    {
        var (handler, user, conversation) = AnsweredCard(
            [new("build", "singleChoice", "What do you want to build?", [new("habit", "Habit"), new("routine", "Routine")])],
            [new("build", ["routine"])], "What do you want to build?\nRoutine");
        var result = await handler.Handle(new(user, conversation, ClientContext: new(Locale: locale)), default);
        result.Value.Turns.Select(turn => turn.Content).Should().Equal("Ask me a choice", "Tell me a little more.", expected, "Tell me what to change.");
    }

    [Theory]
    [InlineData("en", "Morning, Evening, Late, 1,250.5 min, and Yes")]
    [InlineData("pt-BR", "Morning, Evening, Late, 1.250,5 min e Sim")]
    public async Task Latest_ShowsEveryAnswerOfACardWithSeveralQuestionsAsOneList(string locale, string expected)
    {
        AiQuestion[] questions =
        [
            new("when", "multipleChoice", "When?", [new("a", "Morning"), new("b", "Evening")], AllowFreeText: true),
            new("long", "slider", "How long?", Min: 0, Max: 2000, Step: 0.5m, Unit: "min"),
            new("ready", "yesNo", "Ready?")
        ];
        AiQuestionAnswer[] answers = [new("when", ["b", "a"], FreeText: " Late "), new("long", Number: 1250.5m), new("ready", Boolean: true)];
        var stored = "When?\nMorning, Evening,  Late \n\nHow long?\n1250.5 min\n\nReady?\n" + (locale == "en" ? "Yes" : "Sim");
        var (handler, user, conversation) = AnsweredCard(questions, answers, stored);
        var result = await handler.Handle(new(user, conversation, ClientContext: new(Locale: locale)), default);
        result.Value.Turns[2].Content.Should().Be(expected);
    }

    [Fact]
    public async Task Latest_KeepsAMessageThatIsNotTheAnswerOfTheCard()
    {
        var (handler, user, conversation) = AnsweredCard(
            [new("build", "singleChoice", "What do you want to build?", [new("habit", "Habit"), new("routine", "Routine")])],
            [new("build", ["routine"])], "What do you want to build?\nHabit");
        var result = await handler.Handle(new(user, conversation, ClientContext: new(Locale: "en")), default);
        result.Value.Turns[2].Content.Should().Be("What do you want to build?\nHabit");
    }

    private static (GetLatestConversationQueryHandler Handler, Guid User, Guid Conversation) AnsweredCard(
        IReadOnlyList<AiQuestion> questions, IReadOnlyList<AiQuestionAnswer> answers, string stored)
    {
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var block = IssuedAiBlock.Create(user, new("question", "", [], [], Questions: questions));
        typeof(IssuedAiBlock).GetProperty(nameof(IssuedAiBlock.AnswerJson))!
            .SetValue(block, IssuedAiBlock.SerializeAnswer(new AiBlockAnswer(block.Id, [], Answers: answers)));
        var response = "{\"aiMessage\":\"Tell me a little more.\",\"parts\":[{\"kind\":\"text\",\"text\":\"Tell me a little more.\"},"
            + "{\"kind\":\"question\",\"block\":{\"blockId\":\"" + block.Id + "\"}}]}";
        var turns = new ConversationDisplayTurn[]
        {
            new(Guid.NewGuid(), 1, "user", DateTime.UtcNow, "Ask me a choice", null, "[]", null),
            new(Guid.NewGuid(), 2, "assistant", DateTime.UtcNow, "Tell me a little more.", response, "[]", null),
            new(Guid.NewGuid(), 3, "user", DateTime.UtcNow, stored, null, "[]", null),
            new(Guid.NewGuid(), 4, "assistant", DateTime.UtcNow, "Tell me what to change.", null, "[]", null)
        };
        var store = Substitute.For<IConversationTurnRecorder>();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(user, Arg.Any<CancellationToken>()).Returns(new[] { FeatureFlagKeys.AiConversationRecording });
        store.GetLatestAsync(user, conversation, null, 40, Arg.Any<CancellationToken>()).Returns(new ConversationPage(conversation, turns, null));
        var blocks = Substitute.For<IIssuedAiBlockStore>();
        blocks.GetAnsweredAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { block.Id })), user, Arg.Any<CancellationToken>())
            .Returns([block]);
        return (new GetLatestConversationQueryHandler(store, flags, SameTitleDetailWriters.NoHabits(), Substitute.For<IGenericRepository<User>>(), blocks),
            user, conversation);
    }

    [Fact]
    public async Task CloseBlock_TakesTheBlockLockBeforeTheStoreCloses()
    {
        var user = Guid.NewGuid();
        var block = Guid.NewGuid();
        var store = Substitute.For<IIssuedAiBlockStore>();
        var work = Substitute.For<IUnitOfWork>();
        work.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task<Result>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Result>>>()(default));
        store.CloseAsync(block, user, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        (await new CloseChatBlockCommandHandler(store, work).Handle(new(user, block), default)).IsSuccess.Should().BeTrue();
        Received.InOrder(() =>
        {
            work.AcquireAdvisoryLockAsync($"astra-blocks:{user}", Arg.Any<CancellationToken>());
            work.AcquireAdvisoryLockAsync($"ai-blocks:{user}", Arg.Any<CancellationToken>());
            store.CloseAsync(block, user, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        });
        new CloseChatBlockCommandValidator().Validate(new CloseChatBlockCommand(user, Guid.Empty)).IsValid.Should().BeFalse();
        new CloseChatBlockCommandValidator().Validate(new CloseChatBlockCommand(Guid.Empty, block)).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(0, null, false)]
    [InlineData(101, null, false)]
    [InlineData(40, 0L, false)]
    [InlineData(40, -1L, false)]
    [InlineData(1, null, true)]
    [InlineData(100, 3L, true)]
    public void LatestValidator_BoundsPageAndCursor(int size, long? before, bool accepted) =>
        new GetLatestConversationQueryValidator().Validate(new GetLatestConversationQuery(Guid.NewGuid(), null, before, size)).IsValid.Should().Be(accepted);
}
