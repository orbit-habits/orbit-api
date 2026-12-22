using FluentAssertions;
using Orbit.Domain.Common;
using Orbit.Domain.Entities;

namespace Orbit.Domain.Tests.Entities;

public class ChatTurnDigestTests
{
    [Fact]
    public void Create_KeepsTheKeyHashFingerprintAndExpiryItIsGiven()
    {
        var userId = Guid.NewGuid();
        var turn = ChatTurn.Create(userId, AgentOperationFingerprint.Compute("chat", """{"key":1}"""),
            AgentOperationFingerprint.Compute("chat", """{"text":1}"""), DateTime.UtcNow.AddMinutes(5));

        var again = ChatTurn.Create(turn.UserId, turn.KeyHash, turn.Fingerprint, turn.ExpiresAtUtc);

        again.UserId.Should().Be(userId);
        again.KeyHash.Should().Be(turn.KeyHash);
        again.Fingerprint.Should().Be(turn.Fingerprint);
        again.ExpiresAtUtc.Should().Be(turn.ExpiresAtUtc);
    }
}
