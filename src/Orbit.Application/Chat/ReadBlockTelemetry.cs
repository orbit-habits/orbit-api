using Microsoft.Extensions.Logging;
using Orbit.Application.Common;
using Orbit.Application.Habits.Services;
using Orbit.Domain.Interfaces;
using Orbit.Domain.Models;

namespace Orbit.Application.Chat;

public static class ReadBlockTelemetry
{
    public static void Capture(IProductAnalytics analytics, ILogger logger, Guid userId,
        string eventName, ReadBlockMetadata read, string kind, string? metric = null, string outcome = "succeeded") =>
        AnalyticsCapture.SafeCaptureUserEvent(analytics, logger, userId, null, eventName,
            Properties(read, kind, metric, outcome));

    public static Dictionary<string, object> Properties(ReadBlockMetadata? read, string kind,
        string? metric = null, string outcome = "succeeded") => new()
        {
            ["kind"] = kind,
            ["query_family"] = read is not null && ReadBlockFactory.Supports(read.QueryFamily) ? read.QueryFamily : "unknown",
            ["metric"] = metric is not null && PeriodAnalyticsCalculator.Metrics.Contains(metric) ? metric : "none",
            ["completeness"] = read?.Completeness ?? "unknown",
            ["outcome"] = outcome
        };
}
