using Orbit.Domain.Models;

namespace Orbit.Domain.Interfaces;

public interface IProactiveCheckinMessageService
{
    /// <summary>The sentence of Orbit for this moment, or null when the AI gave none that can be shown. No fixed sentence takes its place.</summary>
    Task<ProactiveMessage?> GenerateAsync(ProactiveFacts facts, IReadOnlyList<DayTask> openTasks, string language,
        CancellationToken cancellationToken);
}
