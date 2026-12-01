using EnergyMonitor.Core.Model;
using EnergyMonitor.Core.Time;

namespace EnergyMonitor.Core.Alerts;

public static class Visits
{
    /// <summary>
    /// The local days touched by any of <paramref name="visits"/>, both the day of arrival and the day of
    /// departure. A visit that is still open runs up to <paramref name="now"/>.
    /// </summary>
    public static IReadOnlySet<DateOnly> Days(IEnumerable<Visit> visits, DateTimeOffset now, TimeZoneInfo zone)
    {
        var days = new HashSet<DateOnly>();
        foreach (var visit in visits)
        {
            var end = visit.EndedAtUtc ?? now;
            if (end < visit.StartedAtUtc)
            {
                continue;
            }

            days.UnionWith(LocalDay.Range(LocalDay.Of(visit.StartedAtUtc, zone), LocalDay.Of(end, zone)));
        }

        return days;
    }
}
