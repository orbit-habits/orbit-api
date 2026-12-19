namespace Orbit.Application.Common;

/// <summary>
/// Carries the times of one streamed model call from the AI client to the log line of the caller.
/// Each time counts from the dispatch of the model request. A buffered call leaves every time null.
/// </summary>
public sealed class ModelStreamTiming
{
    private static readonly AsyncLocal<ModelStreamTiming?> Active = new();

    public static ModelStreamTiming? Current => Active.Value;

    public long? FirstTokenMs { get; set; }

    /// <summary>The time at which the answer object closed, so that no more of its fields can arrive.</summary>
    public long? AnswerCompleteMs { get; set; }

    public long? TotalMs { get; set; }

    public static ModelStreamTiming Begin() => Active.Value = new ModelStreamTiming();
}
