using Orbit.Domain.Common;
using Orbit.Domain.Models;

namespace Orbit.Domain.Interfaces;

public interface IAiIntentService
{
    Task<Result<AiResponse>> SendWithToolsAsync(
        AiToolRequest request,
        Func<AiStreamEvent, Task>? streamSink = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the model the outputs of its calls and gets its next step. <paramref name="note"/> is one line of the server.
    /// <paramref name="answerNow"/> takes the tools away, so the model writes its answer.
    /// </summary>
    Task<Result<AiResponse>> ContinueAsync(
        AiConversationContext conversationContext,
        IReadOnlyList<AiToolOutput> outputs,
        string? note = null,
        bool answerNow = false,
        Func<AiStreamEvent, Task>? streamSink = null,
        CancellationToken cancellationToken = default);
}
