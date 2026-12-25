using FluentAssertions;
using NSubstitute;
using Orbit.Application.Chat;
using Orbit.Domain.Interfaces;

namespace Orbit.Application.Tests.Chat;

public sealed class AiBlockLockTests
{
    [Fact]
    public async Task Acquire_TakesThePreviousKeyAndThenTheNewKeyInTheCallersTransaction()
    {
        var user = Guid.NewGuid();
        var work = Substitute.For<IUnitOfWork>();

        await AiBlockLock.AcquireAsync(work, user, CancellationToken.None);

        AiBlockLock.PreviousKey(user).Should().Be($"astra-blocks:{user}");
        AiBlockLock.Key(user).Should().Be($"ai-blocks:{user}");
        Received.InOrder(() =>
        {
            work.AcquireAdvisoryLockAsync($"astra-blocks:{user}", Arg.Any<CancellationToken>());
            work.AcquireAdvisoryLockAsync($"ai-blocks:{user}", Arg.Any<CancellationToken>());
        });
        work.ReceivedCalls().Should().HaveCount(2);
    }
}
