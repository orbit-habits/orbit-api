namespace Orbit.Infrastructure.Persistence;

/// <summary>
/// The previous column of each renamed user value. Every write stores the same value there, because an installed release reads
/// only that column until the contract stage removes it. https://docs.gitlab.com/development/database/avoiding_downtime_in_migrations
/// </summary>
public static class LegacyUserColumns
{
    public const string ProactiveAiEnabled = "ProactiveAstraEnabled";
    public const string HasTriedAi = "HasTriedAstra";
}
