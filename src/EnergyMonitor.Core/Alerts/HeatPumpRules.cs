using EnergyMonitor.Core.Model;
using EnergyMonitor.Core.Text;
using EnergyMonitor.Core.Time;

namespace EnergyMonitor.Core.Alerts;

/// <summary>
/// Rules for a property's heat pump, evaluated on every collection (every 15 minutes) rather than per day.
/// Pure, like <see cref="RuleEngine"/>: the same reading and events always give the same result.
/// </summary>
public static class HeatPumpRules
{
    /// <summary>A cold event closes only this far above the limit, so a reading that wobbles around it does not flap.</summary>
    public const double HysteresisC = 1;

    /// <summary>The collector's error code for an API key Sensibo refuses.</summary>
    public const string KeyRejected = "sensibo_key_rejected";

    /// <summary>
    /// Evaluates a property's heat pump rules on its latest <paramref name="reading"/>. Without a reading (the pump
    /// was unlinked or is gone) or with a rule disabled, that rule's open event is closed, so the house never stays
    /// in alarm about something nobody watches any more.
    /// </summary>
    /// <param name="recent">The recorded indoor temperatures of at least the last <see cref="RuleParams.DropHours"/>, for the drop rule.</param>
    /// <param name="visiting">A visit is going on: someone is in the house, so a fall (aired out, a door left open) is not judged.</param>
    public static RuleEvaluation EvaluateProperty(
        Property property,
        IReadOnlyList<AlertRule> rules,
        HeatPumpReading? reading,
        IReadOnlyList<AlertEvent> existing,
        DateTimeOffset now,
        TimeZoneInfo zone,
        IReadOnlyList<(DateTimeOffset Time, double C)>? recent = null,
        bool visiting = false)
    {
        var work = new RuleEngine.WorkingSet(existing);
        var today = LocalDay.Of(now, zone);

        foreach (var type in AlertRule.HeatPumpRuleTypes)
        {
            var watched = reading is not null && rules.Any(r => r.Type == type && r.Enabled);
            if (!watched && Open(work, property.Id, type) is { } orphan)
            {
                work.Update(orphan with { State = AlertState.Closed, ClosedAtUtc = now });
            }
        }

        if (reading is null)
        {
            return work.ToResult();
        }

        if (rules.FirstOrDefault(r => r.Type == RuleType.IndoorTooCold) is { Enabled: true } cold
            && reading.Online && reading.TemperatureC is { } temperature)
        {
            EvaluateCold(property, cold, temperature, reading.MeasuredAtUtc ?? now, today, now, zone, work);
        }

        if (rules.FirstOrDefault(r => r.Type == RuleType.IndoorTemperatureDrop) is { Enabled: true } drop && reading.Online)
        {
            EvaluateDrop(property, drop, reading, recent ?? [], visiting, today, now, zone, work);
        }

        if (rules.FirstOrDefault(r => r.Type == RuleType.HeatPumpOffline) is { Enabled: true } offline)
        {
            EvaluateOffline(property, offline, reading, today, now, zone, work);
        }

        return work.ToResult();
    }

    private static void EvaluateCold(
        Property property, AlertRule rule, double temperature, DateTimeOffset measuredAt, DateOnly today, DateTimeOffset now, TimeZoneInfo zone, RuleEngine.WorkingSet work)
    {
        var p = rule.Params;
        var threshold = p.MinTemperatureC;
        var open = Open(work, property.Id, RuleType.IndoorTooCold);

        if (temperature < threshold)
        {
            if (open is null)
            {
                var severity = p.SustainedMinutes <= 0 ? AlertSeverity.Alarm : AlertSeverity.Observer;
                work.Create(new AlertEvent(
                    property.Id, rule.Id, rule.Type, today, today, severity, AlertState.Open, temperature, null, threshold,
                    ExplainCold(temperature, threshold, measuredAt, zone, null), p, now, Sequence: NextSequence(work, property.Id, rule.Type, today)));
                return;
            }

            var minutes = (now - open.CreatedAtUtc).TotalMinutes;
            var escalated = minutes >= p.SustainedMinutes ? AlertSeverity.Alarm : open.Severity;
            work.Update(open with
            {
                LastLocalDate = today,
                Severity = escalated,
                Observed = temperature,
                Threshold = threshold,
                ParamsSnapshot = p,
                Explanation = ExplainCold(temperature, threshold, measuredAt, zone, escalated == AlertSeverity.Alarm ? minutes : null),
            });
            return;
        }

        if (open is null)
        {
            return;
        }

        work.Update(temperature >= threshold + HysteresisC
            ? open with { State = AlertState.Closed, ClosedAtUtc = now, Observed = temperature }
            : open with { LastLocalDate = today, Observed = temperature });
    }

    private static string ExplainCold(double temperature, double threshold, DateTimeOffset measuredAt, TimeZoneInfo zone, double? minutes)
    {
        var text = $"Indetemperaturen er {Da.Celsius(temperature)} kl. {Da.Time(TimeZoneInfo.ConvertTime(measuredAt, zone))}, under grænsen på {Da.Celsius(threshold)}.";
        if (minutes is { } m)
        {
            text += $" Det har den været i over {Duration(m)}.";
        }

        return text + " Tjek varmepumpen og strømmen i huset.";
    }

    /// <summary>
    /// A fall of <see cref="RuleParams.DropC"/> from the highest temperature of the last <see cref="RuleParams.DropHours"/>,
    /// while the heat pump is heating and the house is below its target: the pump is not keeping the house warm,
    /// long before the frost limit is reached. A fall towards a lowered target, or with the pump off or cooling
    /// (a summer night), is not judged. Closed when the house is back within <see cref="HysteresisC"/> of where it
    /// fell from (or of the target, if that is lower), when the pump stops heating, or when a visit starts.
    /// The fall is judged on the recorded series alone, current value included: with a Room Sensor the latest
    /// reading is the sensor's, the history the pod's own, and comparing the two would be a false fall.
    /// </summary>
    private static void EvaluateDrop(
        Property property, AlertRule rule, HeatPumpReading reading, IReadOnlyList<(DateTimeOffset Time, double C)> recent,
        bool visiting, DateOnly today, DateTimeOffset now, TimeZoneInfo zone, RuleEngine.WorkingSet work)
    {
        var p = rule.Params;
        var open = Open(work, property.Id, RuleType.IndoorTemperatureDrop);
        var heating = reading.On is not false && reading.Mode is null or "heat" or "auto";

        if (!heating || visiting)
        {
            if (open is not null)
            {
                work.Update(open with { State = AlertState.Closed, ClosedAtUtc = now });
            }

            return;
        }

        if (recent.Count == 0)
        {
            return;
        }

        var (measuredAt, current) = recent.MaxBy(r => r.Time);
        var target = TargetC(reading);

        if (open is not null)
        {
            var from = open.Baseline ?? current;
            if (current >= Math.Min(from, target ?? from) - HysteresisC)
            {
                work.Update(open with { State = AlertState.Closed, ClosedAtUtc = now, Observed = current });
                return;
            }

            work.Update(open with
            {
                LastLocalDate = today,
                Observed = current,
                Explanation = ExplainDrop(from, null, current, measuredAt, reading, zone),
            });
            return;
        }

        var peak = recent.Where(r => r.Time >= measuredAt.AddHours(-p.DropHours)).MaxBy(r => r.C);
        if (peak.C - current < p.DropC || (target is { } t && current >= t - HysteresisC))
        {
            return;
        }

        work.Create(new AlertEvent(
            property.Id, rule.Id, rule.Type, today, today, AlertSeverity.Alarm, AlertState.Open, current, peak.C, peak.C - p.DropC,
            ExplainDrop(peak.C, peak.Time, current, measuredAt, reading, zone), p, now,
            Sequence: NextSequence(work, property.Id, rule.Type, today)));
    }

    private static string ExplainDrop(double from, DateTimeOffset? fromTime, double current, DateTimeOffset measuredAt, HeatPumpReading reading, TimeZoneInfo zone)
    {
        string At(DateTimeOffset utc) => $"kl. {Da.Time(TimeZoneInfo.ConvertTime(utc, zone))}";
        var text = $"Indetemperaturen er faldet fra {Da.Celsius(from)}{(fromTime is { } f ? " " + At(f) : "")} til {Da.Celsius(current)} {At(measuredAt)}";
        if (reading.On == true)
        {
            text += $", selvom varmepumpen står på {Da.HeatPumpMode(reading.Mode)}";
            if (TargetC(reading) is { } target)
            {
                text += $" {Da.Celsius(target)}";
            }
        }

        return text + ". Tjek varmepumpen og strømmen i huset.";
    }

    /// <summary>The heat pump's target in °C, whatever unit it is set in.</summary>
    private static double? TargetC(HeatPumpReading reading) => reading.TargetTemperature switch
    {
        null => null,
        { } f when reading.TemperatureUnit == "F" => (f - 32) * 5 / 9,
        { } c => c,
    };

    private static void EvaluateOffline(
        Property property, AlertRule rule, HeatPumpReading reading, DateOnly today, DateTimeOffset now, TimeZoneInfo zone, RuleEngine.WorkingSet work)
    {
        var p = rule.Params;
        var seen = reading.LastSeenUtc ?? reading.MeasuredAtUtc;
        var open = Open(work, property.Id, RuleType.HeatPumpOffline);

        if (reading.Online)
        {
            if (open is not null)
            {
                work.Update(open with { State = AlertState.Closed, ClosedAtUtc = now });
            }

            return;
        }

        var minutes = seen is { } s ? (now - s).TotalMinutes : (double?)null;
        if (open is not null || minutes <= p.OfflineMinutes)
        {
            return;
        }

        var explanation = seen is { } last
            ? $"Varmepumpen har ikke haft forbindelse til Sensibo i over {Duration(minutes!.Value)} (sidst set {LastSeen(last, zone)}). Det kan skyldes strømsvigt eller manglende internet i huset."
            : "Varmepumpen har ikke forbindelse til Sensibo. Det kan skyldes strømsvigt eller manglende internet i huset.";
        work.Create(new AlertEvent(
            property.Id, rule.Id, rule.Type, today, today, AlertSeverity.Alarm, AlertState.Open,
            minutes is { } observed ? Math.Floor(observed) : null, null, p.OfflineMinutes, explanation, p, now,
            Sequence: NextSequence(work, property.Id, rule.Type, today)));
    }

    /// <summary>
    /// Technical alarm about Sensibo itself: a rejected API key at once, other failures after
    /// <see cref="RuleParams.ConsecutiveFailures"/> collections in a row. The first success closes it.
    /// </summary>
    public static RuleEvaluation EvaluateSource(
        int consecutiveFailures,
        string? lastError,
        IReadOnlyList<AlertEvent> existing,
        RuleParams p,
        DateTimeOffset now,
        TimeZoneInfo zone)
    {
        const string system = AlertEvent.SystemPropertyId;
        var work = new RuleEngine.WorkingSet(existing);
        var open = Open(work, system, RuleType.SensiboFailure);

        if (consecutiveFailures == 0)
        {
            if (open is not null)
            {
                work.Update(open with { State = AlertState.Closed, ClosedAtUtc = now });
            }

            return work.ToResult();
        }

        var rejected = lastError == KeyRejected;
        if (open is not null || (!rejected && consecutiveFailures < p.ConsecutiveFailures))
        {
            return work.ToResult();
        }

        var today = LocalDay.Of(now, zone);
        var explanation = rejected
            ? "Sensibo afviste API-nøglen, så varmepumpen overvåges ikke. Opret en ny nøgle på home.sensibo.com og opdater Sensibo--ApiKey i Key Vault."
            : $"{consecutiveFailures} hentninger fra Sensibo i træk er fejlet (seneste fejl: {lastError ?? "ukendt"}). Varmepumpen overvåges ikke, så længe det står på.";
        work.Create(new AlertEvent(
            system, RuleType.SensiboFailure.ToString(), RuleType.SensiboFailure, today, today, AlertSeverity.Alarm, AlertState.Open,
            consecutiveFailures, null, p.ConsecutiveFailures, explanation, p, now, Sequence: NextSequence(work, system, RuleType.SensiboFailure, today)));
        return work.ToResult();
    }

    /// <summary>"sidst set 14/11 kl. 09:59" without the prefix, in the property's local time.</summary>
    public static string LastSeen(DateTimeOffset utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(utc, zone);
        return $"{Da.ShortDate(DateOnly.FromDateTime(local.DateTime))} kl. {Da.Time(local)}";
    }

    private static AlertEvent? Open(RuleEngine.WorkingSet work, string propertyId, RuleType type) =>
        work.All.Where(e => e.PropertyId == propertyId && e.RuleType == type && e.State == AlertState.Open).MaxBy(e => e.CreatedAtUtc);

    private static int NextSequence(RuleEngine.WorkingSet work, string propertyId, RuleType type, DateOnly day)
    {
        var sameDay = work.All.Where(e => e.PropertyId == propertyId && e.RuleType == type && e.FirstLocalDate == day).ToList();
        return sameDay.Count == 0 ? 0 : sameDay.Max(e => e.Sequence) + 1;
    }

    private static string Duration(double minutes) =>
        minutes >= 120 ? $"{Math.Floor(minutes / 60):0} timer" : $"{Math.Floor(minutes):0} min";
}
