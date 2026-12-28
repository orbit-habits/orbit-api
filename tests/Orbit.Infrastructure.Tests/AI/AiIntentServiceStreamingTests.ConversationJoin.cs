using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Services;

namespace Orbit.Infrastructure.Tests.AI;

public partial class AiIntentServiceStreamingTests
{
    [Fact]
    public async Task ServerConversation_FirstMessageOfADeviceThatKnewNoConversation_JoinsTheLatestOne()
    {
        using var fixture = new ConversationTurnRecorderTests.Fixture();
        await fixture.Store.RecordAsync(fixture.Capture() with { UserContent = "Alpha one", AssistantContent = "Alpha answer" });
        var pending = new PendingAgentOperationStore(fixture.Db, Options.Create(new AgentPlatformSettings()), fixture.Flags);
        var model = Substitute.For<IAiIntentService>();
        IReadOnlyList<ChatHistoryMessage>? read = null;
        model.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                read = call.Arg<AiToolRequest>().History;
                return Result.Success(new AiResponse { TextMessage = "Beta answer" });
            });
        var otherDevice = Guid.NewGuid();

        var reply = await ConversationHandler(fixture, model, pending).Handle(new(fixture.User.Id, "Beta two",
            ClientContext: new(ConversationId: otherDevice, Locale: "en")), default);

        reply.IsSuccess.Should().BeTrue(reply.Error);
        reply.Value.ConversationId.Should().Be(fixture.ConversationId);
        read!.Select(message => message.Content).Should().Contain("Alpha one", "the model reads the turn of the other device");
        var turns = await fixture.Db.ConversationTurns.AsNoTracking().OrderBy(turn => turn.TurnOrder).ToListAsync();
        turns.Select(turn => (turn.ConversationId, turn.TurnOrder)).Should().Equal(
            (fixture.ConversationId, 1L), (fixture.ConversationId, 2L), (fixture.ConversationId, 3L), (fixture.ConversationId, 4L));
        (await fixture.Store.GetLatestAsync(fixture.User.Id, null, null, 40))!.Turns.Select(turn => turn.Content)
            .Should().Equal("Alpha one", "Alpha answer", "Beta two", "Beta answer");
    }

    [Fact]
    public async Task ServerConversation_TwoFirstMessagesAtOnce_EndInOneConversation()
    {
        using var fixture = new ConversationTurnRecorderTests.Fixture();
        var pending = new PendingAgentOperationStore(fixture.Db, Options.Create(new AgentPlatformSettings()), fixture.Flags);
        var model = Substitute.For<IAiIntentService>();
        var firstDevice = fixture.Capture() with { UserContent = "Alpha one", AssistantContent = "Alpha answer" };
        model.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                (await fixture.Store.RecordAsync(firstDevice)).Should().BeTrue("the other device commits its first message while this one waits for its answer");
                return Result.Success(new AiResponse { TextMessage = "Beta answer" });
            });

        var reply = await ConversationHandler(fixture, model, pending).Handle(new(fixture.User.Id, "Beta two",
            ClientContext: new(ConversationId: Guid.NewGuid(), Locale: "en")), default);

        reply.IsSuccess.Should().BeTrue(reply.Error);
        reply.Value.ConversationId.Should().Be(fixture.ConversationId, "the answer carries the conversation that holds the turn");
        (await fixture.Db.ConversationTurns.Select(turn => turn.ConversationId).Distinct().ToListAsync()).Should().Equal(fixture.ConversationId);
        (await fixture.Store.GetLatestAsync(fixture.User.Id, null, null, 40))!.Turns.Select(turn => turn.Content)
            .Should().Equal("Alpha one", "Alpha answer", "Beta two", "Beta answer");
    }

    [Fact]
    public async Task ServerConversation_IdOfAnotherPerson_IsStillNotFound()
    {
        using var fixture = new ConversationTurnRecorderTests.Fixture();
        await fixture.Store.RecordAsync(fixture.Capture() with { UserContent = "Mine" });
        var stranger = User.Create("Stranger", "stranger@example.com").Value;
        fixture.Db.Users.Add(stranger);
        await fixture.Db.SaveChangesAsync();
        var foreign = Guid.NewGuid();
        fixture.Flags.GetEnabledKeysForUserAsync(stranger.Id, Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns([FeatureFlagKeys.AiConversationRecording]);
        (await fixture.Store.RecordAsync(new ConversationTurnCapture(stranger.Id, Guid.NewGuid(), DateTime.UtcNow, "Theirs", "Their answer", "[]", true,
            ConversationId: foreign))).Should().BeTrue();
        var pending = new PendingAgentOperationStore(fixture.Db, Options.Create(new AgentPlatformSettings()), fixture.Flags);
        var model = Substitute.For<IAiIntentService>();
        model.SendWithToolsAsync(Arg.Any<AiToolRequest>(), Arg.Any<Func<AiStreamEvent, Task>?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success(new AiResponse { TextMessage = "Answer" }));

        var reply = await ConversationHandler(fixture, model, pending).Handle(new(fixture.User.Id, "Hello",
            ClientContext: new(ConversationId: foreign, Locale: "en")), default);

        reply.IsFailure.Should().BeTrue();
        reply.ErrorCode.Should().Be(ConversationErrors.NotFoundCode);
        (await fixture.Db.ConversationTurns.CountAsync(turn => turn.UserId == fixture.User.Id)).Should().Be(2);
    }
}
