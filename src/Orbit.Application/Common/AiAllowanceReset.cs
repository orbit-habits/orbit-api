using Orbit.Domain.Common;
using Orbit.Domain.Entities;

namespace Orbit.Application.Common;

public static class AiAllowanceReset
{
    public static DateTime GetResetsAtUtc(User user, DateOnly userToday)
    {
        var period = AiAllowancePeriod.ActiveFor(userToday, user.HasProAccess, user.WeekStartDay, user.AiMessagesWeekStart);
        var zone = TimeZoneHelper.FindTimeZone(user.TimeZone, userId: user.Id);
        return TimeZoneHelper.StartOfDayUtc(period.End, zone);
    }
}
