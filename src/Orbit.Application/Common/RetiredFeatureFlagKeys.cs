namespace Orbit.Application.Common;

/// <summary>
/// Each flag key whose row is gone because every screen took its on state. The config answer still sends the key on, because an
/// installed release reads it, and a config that omits a key turns it off there. A key leaves with the release that raises
/// <see cref="AppConfigKeys.MinSupportedVersion"/> past every app that reads it.
/// https://docs.gitlab.com/development/database/avoiding_downtime_in_migrations
/// </summary>
public static class RetiredFeatureFlagKeys
{
    public static readonly IReadOnlyList<string> ServedOn = ["orbit_guided_flows"];
}
