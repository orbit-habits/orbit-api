using FluentAssertions;
using Orbit.Application.Chat;
using Orbit.Application.Chat.Commands;
using Orbit.Domain.Entities;

namespace Orbit.Application.Tests.Chat;

public class ChatTurnDigestTests
{
    [Fact]
    public void Create_KeepsTheIdentityDigestsOfTheCommandItIsGiven()
    {
        var userId = Guid.NewGuid();
        var turn = ChatTurn.Create(userId, ChatTurnIdentity.HashKey("retry-key"),
            ChatTurnIdentity.Fingerprint(new ProcessUserChatCommand(userId, "Hello")), DateTime.UtcNow.AddMinutes(5));

        var again = ChatTurn.Create(turn.UserId, turn.KeyHash, turn.Fingerprint, turn.ExpiresAtUtc);

        again.UserId.Should().Be(userId);
        again.KeyHash.Should().Be(turn.KeyHash);
        again.Fingerprint.Should().Be(turn.Fingerprint);
        again.ExpiresAtUtc.Should().Be(turn.ExpiresAtUtc);
    }
}
