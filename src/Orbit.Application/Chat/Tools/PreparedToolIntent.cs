using System.Collections;
using System.Text.Json;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools;

/// <summary>
/// Prepares intent and checks the original arguments without dispatching commands, reserving
/// approval, changing user or security state, or producing external effects. Returns null
/// when the tool cannot establish that preparation from its own execution semantics.
/// </summary>
public interface IPreparedIntentTool : IAiTool, IArgumentCheckTool
{
    Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct);
}

/// <summary>The arguments that run, after the ordinary command or domain preparation of the tool accepted them.</summary>
public sealed record PreparedToolIntent(JsonElement ExecutionArguments)
{
    public Result ArgumentValidation { get; init; } = Result.Success();

    internal static IReadOnlyList<T> Values<T>(IEnumerable<T> values) => new IntentValues<T>(values);

    private sealed class IntentValues<T>(IEnumerable<T> values) : IReadOnlyList<T>
    {
        private readonly T[] _values = values.ToArray();
        public int Count => _values.Length;
        public T this[int index] => _values[index];
        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)_values).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        public override bool Equals(object? obj) => obj is IntentValues<T> other && _values.SequenceEqual(other._values);
        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var value in _values)
                hash.Add(value);
            return hash.ToHashCode();
        }
    }
}
