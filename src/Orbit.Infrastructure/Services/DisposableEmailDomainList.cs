using System.Collections.Frozen;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Orbit.Domain.Interfaces;
using Orbit.Infrastructure.Services.Hosting;

namespace Orbit.Infrastructure.Services;

/// <summary>
/// Holds the public disposable-domain list in memory. Each process starts from the embedded copy and
/// refreshes it from upstream once a day. A list that fails the acceptance checks is never used.
/// </summary>
public sealed partial class DisposableEmailDomainList(
    IHttpClientFactory httpClientFactory,
    ILogger<DisposableEmailDomainList> logger) : ScheduledServiceBase, IDisposableEmailDomains
{
    public const string HttpClientName = "DisposableEmailDomains";
    public const string SourceUrl =
        "https://raw.githubusercontent.com/disposable-email-domains/disposable-email-domains/main/disposable_email_blocklist.conf";

    private const string EmbeddedListName = "disposable_email_blocklist.conf.gz";
    private const int MinimumDomainCount = 10_000;
    private const string CanaryDomain = "mailinator.com";

    private static readonly string[] ProtectedDomains =
    [
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "yahoo.com", "icloud.com",
        "me.com", "proton.me", "uol.com.br", "bol.com.br", "terra.com.br", "privaterelay.appleid.com", "useorbit.org",
    ];

    private volatile FrozenSet<string> _domains = LoadEmbedded();

    protected override TimeSpan Interval => TimeSpan.FromHours(24);

    public bool Contains(string emailAddress) =>
        Covers(_domains, emailAddress[(emailAddress.LastIndexOf('@') + 1)..].Trim().TrimEnd('.').ToLowerInvariant());

    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            var candidate = Parse(await client.GetStringAsync(new Uri(SourceUrl), cancellationToken));
            if (candidate.Count >= MinimumDomainCount
                && candidate.Contains(CanaryDomain)
                && !ProtectedDomains.Any(domain => Covers(candidate, domain)))
            {
                _domains = candidate;
                return;
            }

            LogListRejected(logger, candidate.Count);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogRefreshFailed(logger, exception);
        }
    }

    protected override Task ExecuteTickAsync(CancellationToken stoppingToken) => RefreshAsync(stoppingToken);

    private static bool Covers(FrozenSet<string> domains, string domain)
    {
        while (!domains.Contains(domain))
        {
            var dot = domain.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
                return false;
            domain = domain[(dot + 1)..];
        }

        return true;
    }

    private static FrozenSet<string> Parse(string list) =>
        list.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.ToLowerInvariant())
            .ToFrozenSet(StringComparer.Ordinal);

    private static FrozenSet<string> LoadEmbedded()
    {
        using var resource = typeof(DisposableEmailDomainList).Assembly.GetManifestResourceStream(EmbeddedListName)
            ?? throw new InvalidOperationException($"Embedded resource {EmbeddedListName} is missing.");
        using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress));
        return Parse(reader.ReadToEnd());
    }

    protected override void LogStarted() => LogServiceStarted(logger);

    protected override void LogStopped() => LogServiceStopped(logger);

    protected override void LogTickError(Exception ex) => LogRefreshFailed(logger, ex);

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "DisposableEmailDomainList started")]
    private static partial void LogServiceStarted(ILogger logger);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "DisposableEmailDomainList stopped")]
    private static partial void LogServiceStopped(ILogger logger);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Disposable domain list refresh failed; the list in use stays")]
    private static partial void LogRefreshFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Disposable domain list with {Count} domains was rejected; the list in use stays")]
    private static partial void LogListRejected(ILogger logger, int count);
}
