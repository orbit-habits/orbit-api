using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Application.Common;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;
using Orbit.Domain.Events;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;
using Orbit.Infrastructure.Configuration;
using Orbit.Infrastructure.Events;
using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Services;
using Orbit.Infrastructure.Tests.Persistence;

namespace Orbit.Infrastructure.Tests.Services;

/// <summary>A person talks to Orbit on two devices: each turn and each delete reaches the other device, and two first messages end in one conversation.</summary>
public sealed class ConversationSyncRecorderTests : IDisposable
{
    private readonly IAccountEventBus _bus = Substitute.For<IAccountEventBus>();
    private readonly HttpContextAccessor _accessor = new() { HttpContext = new DefaultHttpContext() };
    private readonly IObjectStorageService _storage = Substitute.For<IObjectStorageService>();
    private readonly AccountEventCollector _collector;
    private readonly SqliteOrbitDbContextFactory _factory;
    private readonly ConversationTurnRecorder _recorder;
    private readonly User _user;
    private readonly Guid _conversationId = Guid.NewGuid();

    public ConversationSyncRecorderTests()
    {
        var encryption = new EncryptionService(Options.Create(new EncryptionSettings { Key = Convert.ToBase64String(new byte[32]) }), NullLogger<EncryptionService>.Instance);
        _collector = new AccountEventCollector(_bus, _accessor);
        _factory = new SqliteOrbitDbContextFactory(encryption, _collector, new AccountEventTransactionInterceptor(_collector));
        _user = User.Create("Person", "two-devices@example.com").Value;
        _factory.Context.Users.Add(_user);
        _factory.Context.SaveChanges();
        var flags = Substitute.For<IFeatureFlagService>();
        flags.GetEnabledKeysForUserAsync(_user.Id, Arg.Any<CancellationToken>(), Arg.Any<bool>()).Returns([FeatureFlagKeys.AiConversationRecording]);
        _recorder = new ConversationTurnRecorder(_factory.Context, new UnitOfWork(_factory.Context, new DatabaseConnectionSettings(), _collector),
            flags, encryption, _storage, Options.Create(new AiSettings { Model = "model" }), NullLogger<ConversationTurnRecorder>.Instance, _collector);
        _accessor.HttpContext!.Request.Headers["X-Orbit-Event-Origin"] = "phone";
        _bus.ClearReceivedCalls();
    }

    public void Dispose() => _factory.Dispose();

    private ConversationTurnCapture Capture(Guid conversationId, string text, bool image = false) => new(_user.Id, Guid.NewGuid(), DateTime.UtcNow,
        text, $"Answer to {text}", "[]", true, ConversationId: conversationId, Placement: new ConversationPlacement(),
        ImageData: image ? [1, 2, 3, 4] : null, ImageMimeType: image ? "image/png" : null);

    [Fact]
    public async Task Turn_PublishesAConversationEventThatInstalledAppsDrop_AndNoAccountChange()
    {
        (await _recorder.RecordAsync(Capture(_conversationId, "Alpha one"))).Should().BeTrue();

        _bus.Received(1).PublishConversation(_user.Id, Arg.Is<AccountEventPayload>(payload => payload.Origin == "phone"
            && payload.Changes.Single().Kind == "conversation" && payload.Changes.Single().Op == "create"
            && payload.Changes.Single().Ids.Single() == _conversationId));
        _bus.DidNotReceiveWithAnyArgs().Publish(default, default!, default);
    }

    [Fact]
    public async Task Delete_PublishesAConversationEvent_ThoughTheRowsLeaveWithoutTheChangeTracker()
    {
        await _recorder.RecordAsync(Capture(_conversationId, "Alpha one"));
        _bus.ClearReceivedCalls();
        _accessor.HttpContext!.Request.Headers["X-Orbit-Event-Origin"] = "computer";

        (await _recorder.DeleteAsync(_user.Id, _conversationId)).Should().BeTrue();

        _bus.Received(1).PublishConversation(_user.Id, Arg.Is<AccountEventPayload>(payload => payload.Origin == "computer"
            && payload.Changes.Single().Op == "delete" && payload.Changes.Single().Ids.Single() == _conversationId));
    }

    [Fact]
    public async Task FirstMessagePreparedBeforeTheOtherCommitted_JoinsUnderTheLock_WithItsPreviewAndOffers()
    {
        await _recorder.RecordAsync(Capture(_conversationId, "Alpha one"));
        var otherDevice = Guid.NewGuid();
        var turn = Capture(otherDevice, "Beta two");
        var preview = Preview(new PendingOperationConversation(otherDevice, turn.CreatedAtUtc));
        _factory.Context.PendingAgentOperations.Add(preview);
        _factory.Context.ConversationOffers.AddRange(ConversationOffer.Create(_user.Id, otherDevice, "kept").Value,
            ConversationOffer.Create(_user.Id, otherDevice, "both").Value, ConversationOffer.Create(_user.Id, _conversationId, "both").Value);
        await _factory.Context.SaveChangesAsync();
        _factory.Context.ChangeTracker.Clear();

        (await _recorder.RecordAsync(turn)).Should().BeTrue();

        turn.Placement!.ConversationId.Should().Be(_conversationId);
        (await _factory.Context.ConversationTurns.Select(row => row.ConversationId).Distinct().ToListAsync()).Should().Equal(_conversationId);
        (await _factory.Context.PendingAgentOperations.AsNoTracking().SingleAsync()).ConversationId.Should().Be(_conversationId);
        (await _factory.Context.ConversationOffers.AsNoTracking().Select(offer => new { offer.ConversationId, offer.OfferKey }).ToListAsync())
            .Should().BeEquivalentTo([new { ConversationId = _conversationId, OfferKey = "both" }, new { ConversationId = _conversationId, OfferKey = "kept" }]);
        (await _recorder.GetLatestAsync(_user.Id, null, null, 40))!.Turns.Select(row => (row.Order, row.Content))
            .Should().Equal((1, "Alpha one"), (2, "Answer to Alpha one"), (3, "Beta two"), (4, "Answer to Beta two"));
    }

    [Fact]
    public async Task FirstMessageWithAnImage_JoinsAndStoresTheImageUnderTheJoinedConversation()
    {
        await _recorder.RecordAsync(Capture(_conversationId, "Alpha one"));
        var otherDevice = Guid.NewGuid();
        var turn = Capture(otherDevice, "Beta two", image: true);

        (await _recorder.RecordAsync(turn)).Should().BeTrue();

        turn.Placement!.ConversationId.Should().Be(_conversationId);
        var stored = await _factory.Context.ConversationTurns.AsNoTracking().SingleAsync(row => row.ImageObjectKey != null);
        stored.ConversationId.Should().Be(_conversationId);
        stored.ImageObjectKey.Should().StartWith($"{_user.Id}/conversations/{_conversationId}/");
        await _storage.Received(1).DeletePrivateAsync(Arg.Is<string>(key => key.StartsWith($"{_user.Id}/conversations/{otherDevice}/")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FirstMessageOfAnAccountWithNoConversation_StartsOneWithItsOwnId()
    {
        var turn = Capture(_conversationId, "Alpha one");

        (await _recorder.RecordAsync(turn)).Should().BeTrue();

        turn.Placement!.ConversationId.Should().Be(_conversationId);
        (await _recorder.FindLatestConversationIdAsync(_user.Id)).Should().Be(_conversationId);
    }

    private PendingAgentOperationState Preview(PendingOperationConversation conversation)
    {
        const string arguments = """{"title":"Reservation"}""";
        return PendingAgentOperationState.Create(new()
        {
            UserId = _user.Id,
            Capability = new AgentCapability("habits.write", "Tasks", "Tasks", "habits", "write",
                AgentRiskClass.Low, IsMutation: true, IsPhaseOneReadOnly: false, AgentConfirmationRequirement.FreshConfirmation),
            OperationId = "create_habit",
            ArgumentsJson = arguments,
            Summary = "Reservation",
            OperationFingerprint = AgentOperationFingerprint.Compute("create_habit", arguments),
            Surface = AgentExecutionSurface.Chat,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5),
            Conversation = conversation,
        });
    }
}
