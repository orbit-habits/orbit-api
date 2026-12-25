using Microsoft.Extensions.Logging;

namespace Orbit.Application.Common;

public static class TimeZoneHelper
{
    private static readonly HashSet<string> BrazilTimeZones = new(StringComparer.OrdinalIgnoreCase)
    {
        "America/Araguaina",
        "America/Bahia",
        "America/Belem",
        "America/Boa_Vista",
        "America/Campo_Grande",
        "America/Cuiaba",
        "America/Eirunepe",
        "America/Fortaleza",
        "America/Maceio",
        "America/Manaus",
        "America/Noronha",
        "America/Porto_Velho",
        "America/Recife",
        "America/Rio_Branco",
        "America/Santarem",
        "America/Sao_Paulo",
        "Brazil/Acre",
        "Brazil/DeNoronha",
        "Brazil/East",
        "Brazil/West"
    };

    public static TimeZoneInfo FindTimeZone(string? timeZoneId, ILogger? logger = null, Guid? userId = null)
    {
        if (string.IsNullOrEmpty(timeZoneId))
            return TimeZoneInfo.Utc;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger?.LogWarning(ex, "Unusable timezone {TimeZone} for user {UserId}, falling back to UTC",
                timeZoneId, userId);
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>
    /// The first UTC instant of a local day. When the clock skips midnight, the day starts at the end of the gap.
    /// When midnight happens two times, the day starts at the first one.
    /// </summary>
    public static DateTime StartOfDayUtc(DateOnly date, TimeZoneInfo timeZone)
    {
        var midnight = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (timeZone.IsInvalidTime(midnight))
            midnight = midnight.AddMinutes(1);
        return timeZone.IsAmbiguousTime(midnight)
            ? new DateTimeOffset(midnight, timeZone.GetAmbiguousTimeOffsets(midnight).Max()).UtcDateTime
            : TimeZoneInfo.ConvertTimeToUtc(midnight, timeZone);
    }

    public static bool IsBrazilTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return false;

        return BrazilTimeZones.Contains(timeZoneId.Trim());
    }
}
