using System.Text.Json;
using Orbit.Domain.Common;

namespace Orbit.Application.Chat.Tools;

/// <summary>
/// A write tool whose argument check is its execute path with <c>checkOnly</c> set, so the check and the write
/// apply the same rules.
/// </summary>
public abstract class CheckedAiTool : IAiTool, IArgumentCheckTool
{
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual bool IsReadOnly => false;
    public virtual int Order => int.MaxValue;
    public abstract object GetParameterSchema();
    public virtual object? GetResultSchema() => null;

    public Task<ToolResult> ExecuteAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ExecuteCoreAsync(args, userId, ct, checkOnly: false);

    public Task<Result> CheckArgumentsAsync(JsonElement args, Guid userId, CancellationToken ct) =>
        ChatToolArgumentCheck.CheckAsync(this, args, () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));

    protected abstract Task<ToolResult> ExecuteCoreAsync(JsonElement args, Guid userId, CancellationToken ct, bool checkOnly);
}

/// <summary>A <see cref="CheckedAiTool"/> that can prepare the intent of each of its actions.</summary>
public abstract class PreparedIntentAiTool : CheckedAiTool, IPreparedIntentTool
{
    public Task<PreparedToolIntent?> PrepareIntentAsync(JsonElement args, Guid userId, CancellationToken ct)
    {
        args = OptionalToolArguments.OmitOptionalNulls(args, GetParameterSchema());
        return ChatToolArgumentCheck.PrepareAsync(this, args,
            () => ExecuteCoreAsync(args, userId, ct, checkOnly: true));
    }
}
