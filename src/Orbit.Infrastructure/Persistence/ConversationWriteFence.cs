using Microsoft.EntityFrameworkCore;

namespace Orbit.Infrastructure.Persistence;

internal static class ConversationWriteFence
{
    public static Task<T> ExecuteAsync<T>(OrbitDbContext db, IReadOnlyCollection<Guid> userIds, Func<Task<T>> operation)
    {
        async Task<T> Locked()
        {
            foreach (var userId in userIds.Order())
                await UserRowLock.AcquireAsync(db, userId, CancellationToken.None);
            return await operation();
        }

        return db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? VerifiedTransaction.ExecuteAsync(db, _ => Locked(), () => { }, CancellationToken.None, CancellationToken.None)
            : Locked();
    }
}
