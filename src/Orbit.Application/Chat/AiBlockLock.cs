using Orbit.Domain.Interfaces;

namespace Orbit.Application.Chat;

/// <summary>
/// The advisory lock that orders every issue, answer and close of a user's AI blocks. It takes the previous key and then the new
/// key, always in that order, so this release excludes the previous release, which takes only the previous key, and the contract
/// release, which takes only the new key. https://www.postgresql.org/docs/17/explicit-locking.html#ADVISORY-LOCKS
/// </summary>
public static class AiBlockLock
{
    public static string PreviousKey(Guid userId) => $"astra-blocks:{userId}";

    public static string Key(Guid userId) => $"ai-blocks:{userId}";

    public static async Task AcquireAsync(IUnitOfWork unitOfWork, Guid userId, CancellationToken cancellationToken)
    {
        await unitOfWork.AcquireAdvisoryLockAsync(PreviousKey(userId), cancellationToken);
        await unitOfWork.AcquireAdvisoryLockAsync(Key(userId), cancellationToken);
    }
}
