using System.Text.Json.Serialization;

namespace Orbit.Domain.Models;

public sealed class RecordedModelContext(string json)
{
    [JsonInclude] internal string Json { get; } = json ?? throw new ArgumentNullException(nameof(json));

    public async Task<RecordedModelContext> RewriteAsync(Func<string, Task<string>> rewrite) =>
        new(await (rewrite ?? throw new ArgumentNullException(nameof(rewrite)))(Json));
}

public sealed record RecordedAsk(IReadOnlyList<string> Texts, IReadOnlyList<string> OptionIds);
