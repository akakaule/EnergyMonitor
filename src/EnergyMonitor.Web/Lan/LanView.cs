using System.Globalization;
using System.Net;
using System.Text;
using EnergyMonitor.Core.Abstractions;
using EnergyMonitor.Core.Model;
using EnergyMonitor.Core.Text;
using EnergyMonitor.Core.Time;
using EnergyMonitor.Web.Api;
using EnergyMonitor.Web.Auth;
using EnergyMonitor.Web.HeatPump;
using EnergyMonitor.Web.RoomSensors;
using Microsoft.Extensions.Options;

namespace EnergyMonitor.Web.Lan;

/// <summary>A row of daily mean temperatures under a property's chart, from one device.</summary>
public sealed record IndoorRow(string Label, string Source, IReadOnlyDictionary<DateOnly, double> Means);

/// <summary>
/// A read-only overview for old tablets on the home network, whose browsers cannot run the PWA
/// (the original iPad mini stops at iOS 9: no CSS grid, no time zones in <c>Intl</c>, no ES modules).
/// The page is rendered on the server as plain HTML and CSS without script, and reloads itself.
/// <para>
/// The app listens on <c>Lan:Port</c> for the whole network only with <c>Lan:Enabled</c>; it is off by default.
/// With <c>Lan:Port</c> set, requests that arrive on that port may only <c>GET</c> this page: no API, no MCP,
/// no PWA, so nothing on the network can change a setting or the heat pump. The page itself requires a viewer
/// like the rest of the app; it is open only where the app runs without sign-in.
/// </para>
/// </summary>
public static class LanView
{
    public const string Path = "/lan";

    /// <summary>The page asks the browser to load it again this often; the data changes a few times an hour at most.</summary>
    public const int RefreshSeconds = 300;

    private const string TouchIcon = "/icons/apple-touch-icon.png";

    private static readonly TimeZoneInfo Zone = LocalDay.Zone(Property.DefaultTimeZone);

    /// <summary>A day needs this much of it covered by readings to get a mean temperature.</summary>
    private static readonly TimeSpan MinCovered = TimeSpan.FromHours(20);

    /// <summary>Sensibo is read every 15 minutes with many readings an hour; a longer gap is an outage.</summary>
    private static readonly TimeSpan HeatPumpHold = TimeSpan.FromHours(1);

    /// <summary>The battery room sensor reports about every two hours when the room is steady.</summary>
    private static readonly TimeSpan RoomSensorHold = TimeSpan.FromHours(4);

    /// <summary>Opens <c>Lan:Port</c> on every interface, next to the app's own addresses, when <c>Lan:Enabled</c> is true.</summary>
    public static void ListenOnLan(this WebApplicationBuilder builder)
    {
        if (ListenUrls(builder.Configuration) is { } urls)
        {
            builder.WebHost.UseUrls(urls);
        }
    }

    /// <summary>The addresses to listen on with the LAN port added, or null to leave them as they are: the LAN page is off.</summary>
    internal static string? ListenUrls(IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Lan:Enabled"))
        {
            return null;
        }

        // Without a port the guard below is off; without the app's own addresses, adding one would replace its default.
        var port = configuration.GetValue<int>("Lan:Port");
        return port > 0 && configuration[WebHostDefaults.ServerUrlsKey] is { Length: > 0 } urls
            ? $"{urls};http://0.0.0.0:{port}"
            : throw new InvalidOperationException("Lan:Enabled needs Lan:Port and ASPNETCORE_URLS.");
    }

    /// <summary>Lets requests on the LAN port reach only this page (and its home screen icon).</summary>
    public static void UseLanGuard(this WebApplication app)
    {
        var port = app.Configuration.GetValue<int>("Lan:Port");
        if (port <= 0)
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (context.Connection.LocalPort != port)
            {
                await next();
                return;
            }

            var request = context.Request;
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                context.Response.Headers.Allow = "GET, HEAD";
                return;
            }

            if (request.Path == "/")
            {
                context.Response.Redirect(Path);
                return;
            }

            if (request.Path != Path && request.Path != TouchIcon)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next();
        });
    }

    public static void MapLanView(this WebApplication app) =>
        app.MapGet(Path, async (HttpContext context, IAlertStore alerts, IPropertyStore properties, TimeProvider time, CancellationToken ct) =>
        {
            var list = await Endpoints.PropertySummariesAsync(context.RequestServices, ct);
            var open = await Endpoints.AlertsAsync(properties, alerts, "open", ct);
            var indoor = await IndoorAsync(context.RequestServices, list, ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Content(Render(list, open, time.GetUtcNow(), indoor), "text/html; charset=utf-8");
        }).RequireAuthorization(AuthSetup.Viewer);

    /// <summary>
    /// The mean indoor temperature of each day in a property's chart: from its heat pump ("Inde") and from its
    /// room sensor ("Rum"), whichever it has.
    /// </summary>
    private static async Task<Dictionary<string, IReadOnlyList<IndoorRow>>> IndoorAsync(
        IServiceProvider services, IReadOnlyList<PropertyDto> properties, CancellationToken ct)
    {
        var heatPumpLinks = services.GetRequiredService<IOptionsMonitor<SensiboOptions>>().CurrentValue.Enabled
            ? await services.GetRequiredService<HeatPumpStateService>().GetLinksAsync(ct)
            : [];
        var roomSensors = services.GetRequiredService<IOptionsMonitor<ShellyOptions>>().CurrentValue.Enabled;
        var result = new Dictionary<string, IReadOnlyList<IndoorRow>>();
        foreach (var p in properties.Where(p => p.Sparkline.Count > 0))
        {
            var (from, to) = (p.Sparkline[0].Date, p.Sparkline[^1].Date);
            var rows = new List<IndoorRow>();
            foreach (var link in heatPumpLinks.Where(l => l.PropertyId == p.Id))
            {
                var means = await services.GetRequiredService<HeatPumpStore>().DailyWeightedMeansAsync(link.DeviceId, from, to, Zone, HeatPumpHold, MinCovered, ct);
                rows.Add(new IndoorRow("Inde", "varmepumpen", means));
            }

            if (roomSensors && p.RoomSensorId is { } sensorId)
            {
                var means = await services.GetRequiredService<RoomSensorStore>().DailyWeightedMeansAsync(sensorId, from, to, Zone, RoomSensorHold, MinCovered, ct);
                rows.Add(new IndoorRow("Rum", "rumføleren", means));
            }

            // A device recording since after the chart's days would give a row of dashes.
            result[p.Id] = [.. rows.Where(r => r.Means.Count > 0)];
        }

        return result;
    }

    internal static string Render(
        IReadOnlyList<PropertyDto> properties, IReadOnlyList<AlertDto> alerts, DateTimeOffset now, IReadOnlyDictionary<string, IReadOnlyList<IndoorRow>>? indoor = null)
    {
        var html = new StringBuilder();
        html.Append($"""
            <!DOCTYPE html>
            <html lang="da">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="refresh" content="{RefreshSeconds}">
            <meta name="apple-mobile-web-app-capable" content="yes">
            <meta name="apple-mobile-web-app-title" content="Energi">
            <link rel="apple-touch-icon" href="{TouchIcon}">
            <title>Energi</title>
            <style>{Css}</style>
            </head>
            <body>
            <header class="top">
            <h1>Energi</h1>
            <p class="{(alerts.Count > 0 ? "count count-open" : "count")}">{AlertCount(alerts.Count)}</p>
            <p class="muted small">Opdateret {Clock(now)} · kun visning</p>
            </header>
            """);

        if (properties.Count == 0)
        {
            html.Append("<p class=\"note\">Der er ikke oprettet nogen ejendomme endnu.</p>");
        }

        foreach (var p in properties)
        {
            AppendProperty(html, p, now, indoor?.GetValueOrDefault(p.Id) ?? []);
        }

        html.Append("<h2 class=\"section\">Aktive alarmer</h2>");
        if (alerts.Count == 0)
        {
            html.Append("<p class=\"muted\">Ingen aktive alarmer.</p>");
        }

        foreach (var a in alerts)
        {
            var dates = a.FirstDate == a.LastDate ? Da.LongDate(a.LastDate) : $"{Da.LongDate(a.FirstDate)}–{Da.LongDate(a.LastDate)}";
            html.Append($"""
                <div class="card alert">
                <p><span class="badge {(a.Severity == "Alarm" ? "badge-alarm" : "badge-observer")}">{E(a.Label)}</span> <strong>{E(a.PropertyName)}</strong> <span class="muted small">{E(dates)}</span></p>
                <p>{E(a.Explanation)}</p>
                </div>
                """);
        }

        html.Append("</body></html>");
        return html.ToString();
    }

    private static void AppendProperty(StringBuilder html, PropertyDto p, DateTimeOffset now, IReadOnlyList<IndoorRow> indoorRows)
    {
        html.Append($"""
            <section class="card">
            <div class="head"><h2>{E(p.Name)}</h2><span class="badge badge-{p.Status.ToLowerInvariant()}">{E(p.StatusLabel)}</span></div>
            """);

        var temps = new List<string>();
        if (p.Indoor is { } indoor)
        {
            temps.Add(Reading("Inde", indoor, now, alwaysWhen: false, withHumidity: false));
        }

        if (p.Room is { } room)
        {
            temps.Add(Reading("Rum", room, now, alwaysWhen: false, withHumidity: true));
        }

        if (p.Outdoor is { } outdoor)
        {
            temps.Add(Reading("Ude", outdoor, now, alwaysWhen: true, withHumidity: false));
        }

        if (temps.Count > 0)
        {
            html.Append($"<p class=\"temps\">{string.Concat(temps)}</p>");
        }

        if (p.LatestComplete is { KWh: { } latest } day)
        {
            html.Append($"""
                <p class="hero">{E(Da.KWh(latest))}</p>
                <p class="muted">Seneste komplette døgn · {E(Da.LongDate(day.Date))}</p>
                <p class="compare">{E(Deviation(p))}</p>
                """);
        }
        else
        {
            html.Append($"<p class=\"hero\">–</p><p class=\"muted\">{(p.HasMeteringPoint ? "Ingen komplette døgn modtaget endnu" : "Intet målepunkt er tilknyttet")}</p>");
        }

        html.Append($"""
            <div class="sums">
            <div class="sum"><p class="muted small">Seneste 7 døgn</p><p class="sum-value">{E(p.Sum7 is { } s7 ? Da.KWh(s7) : "–")}</p></div>
            <div class="sum"><p class="muted small">Seneste 30 døgn</p><p class="sum-value">{E(p.Sum30 is { } s30 ? Da.KWh(s30) : "–")}</p></div>
            </div>
            """);

        if (p.Sparkline.Count > 0)
        {
            html.Append($"<p class=\"muted small chart-title\">Forbrug de seneste {p.Sparkline.Count} komplette døgn · kWh</p>");
            var median = p.HasBaseline ? p.Baseline : null;
            html.Append(Chart(p.Sparkline, median, indoorRows));
            if (median is { } m)
            {
                html.Append($"<p class=\"muted small\"><span class=\"dash\"></span> Median {E(Da.KWh(m))}</p>");
            }

            foreach (var row in indoorRows)
            {
                html.Append($"<p class=\"muted small\"><span class=\"temp-key\">{E(row.Label)}</span> Gennemsnitlig temperatur pr. døgn fra {E(row.Source)}</p>");
            }
        }

        if (p.Visit is { } visit)
        {
            html.Append($"<p class=\"note\">I er i {E(p.Name)} siden {E(DayAndTime(visit.StartedAtUtc))}.</p>");
        }

        if (p.IsStale && p.LatestComplete is not null)
        {
            html.Append($"<p class=\"note note-warn\">Nyeste komplette måling er {E(Age(p.DataAgeHours))}.</p>");
        }

        html.Append($"<p class=\"muted small\">Synkroniseret {E(p.LastSuccessfulSyncUtc is { } synced ? DayAndTime(synced) : "aldrig")}{(p.MonitoringEnabled ? "" : " · overvågning på pause")}</p>");
        html.Append("</section>");
    }

    private static string Deviation(PropertyDto p)
    {
        if (p.LatestDuringVisit)
        {
            return "Døgnet var under et besøg og sammenlignes ikke";
        }

        if (!p.HasBaseline || p.Baseline is not { } baseline || p.DeviationPercent is not { } deviation)
        {
            return "Utilstrækkelig historik til sammenligning";
        }

        var rounded = Math.Round(deviation);
        var sign = rounded > 0 ? "+" : rounded < 0 ? "−" : "±";
        return $"{sign}{Math.Abs(rounded).ToString("0", CultureInfo.InvariantCulture)} % i forhold til median {Da.KWh(baseline)}";
    }

    /// <summary>Indoor and room readings show their time only when over an hour old or unknown; outdoor always does, as on the overview.</summary>
    private static string Reading(string label, TemperatureDto t, DateTimeOffset now, bool alwaysWhen, bool withHumidity)
    {
        var text = new StringBuilder($"{label} <strong>{E(Da.Celsius(t.Celsius))}</strong>");
        if (withHumidity && t.Humidity is { } humidity)
        {
            text.Append($" · <strong>{Math.Round(humidity).ToString("0", CultureInfo.InvariantCulture)} %</strong>");
        }

        var note = !t.Online ? "offline" : t.MeasuredAtUtc is not { } at ? "ukendt tidspunkt"
            : alwaysWhen || now - at > TimeSpan.FromHours(1) ? MeasuredAt(at, now) : null;
        if (note is not null)
        {
            text.Append($" <span class=\"muted small\">· {E(note)}</span>");
        }

        return $"<span class=\"temp\">{text}</span>";
    }

    /// <summary>
    /// Daily bars with the value over each and the median as a dashed line behind them. The SVG fills a box that keeps its
    /// shape through padding, since old Safari sizes an inline SVG without a height as 150 pixels tall.
    /// </summary>
    private static string Chart(IReadOnlyList<DayValueDto> days, double? median, IReadOnlyList<IndoorRow> indoor)
    {
        const double width = 700, top = 24, bottom = 196, rowHeight = 24;
        var height = 224 + (indoor.Count * rowHeight);
        var max = Math.Max(days.Max(d => d.KWh ?? 0), median ?? 0);
        if (max <= 0)
        {
            max = 1;
        }

        var scale = (bottom - top) / (max * 1.05);
        var slot = width / days.Count;
        var bar = Math.Min(slot * 0.7, 56);
        var svg = new StringBuilder(
            $"<div class=\"chart\" style=\"padding-bottom: {N(height / width * 100)}%\"><svg viewBox=\"0 0 {N(width)} {N(height)}\" preserveAspectRatio=\"xMidYMid meet\" role=\"img\" aria-label=\"Forbrug pr. døgn\">");
        svg.Append($"<line x1=\"0\" y1=\"{N(bottom)}\" x2=\"{N(width)}\" y2=\"{N(bottom)}\" stroke=\"#c3c2b7\" stroke-width=\"1\"/>");
        if (median is { } m)
        {
            // Behind the bars; it is named under the chart, where it cannot cover a value.
            var y = bottom - (m * scale);
            svg.Append($"<line x1=\"0\" y1=\"{N(y)}\" x2=\"{N(width)}\" y2=\"{N(y)}\" stroke=\"#d4572a\" stroke-width=\"2\" stroke-dasharray=\"6 5\"/>");
        }

        for (var i = 0; i < days.Count; i++)
        {
            var value = days[i].KWh ?? 0;
            var x = (i * slot) + ((slot - bar) / 2);
            var y = bottom - (value * scale);
            var center = (i * slot) + (slot / 2);
            var fill = i == days.Count - 1 ? "#104281" : "#2a78d6";
            svg.Append($"<rect x=\"{N(x)}\" y=\"{N(y)}\" width=\"{N(bar)}\" height=\"{N(bottom - y)}\" rx=\"3\" fill=\"{fill}\"/>");
            svg.Append($"<text x=\"{N(center)}\" y=\"{N(y - 6)}\" text-anchor=\"middle\" font-size=\"13\" fill=\"#52514e\">{value.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',')}</text>");
            svg.Append($"<text x=\"{N(center)}\" y=\"{N(bottom + 20)}\" text-anchor=\"middle\" font-size=\"13\" fill=\"#6f6d68\">{Da.ShortDate(days[i].Date)}</text>");
            for (var r = 0; r < indoor.Count; r++)
            {
                var mean = indoor[r].Means.TryGetValue(days[i].Date, out var c) ? Degrees(c) : "–";
                svg.Append($"<text x=\"{N(center)}\" y=\"{N(bottom + 20 + ((r + 1) * rowHeight))}\" text-anchor=\"middle\" font-size=\"13\" font-weight=\"600\" fill=\"#b8461f\">{mean}</text>");
            }
        }


        svg.Append("</svg></div>");
        return svg.ToString();
    }

    /// <summary>"18,6°": the unit is named under the chart, and the narrow form fits under a bar.</summary>
    private static string Degrees(double celsius) =>
        Math.Round(celsius, 1).ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',').Replace('-', '−') + "°";

    private static string AlertCount(int count) => count switch
    {
        0 => "Ingen aktive alarmer",
        1 => "1 aktiv alarm",
        _ => $"{count} aktive alarmer",
    };

    private static string Age(double? hours) => hours switch
    {
        null => "ingen målinger",
        < 1 => "under 1 time gammel",
        < 48 => $"{Math.Round(hours.Value).ToString("0", CultureInfo.InvariantCulture)} timer gammel",
        _ => $"{Math.Round(hours.Value / 24).ToString("0", CultureInfo.InvariantCulture)} døgn gammel",
    };

    /// <summary>"kl. 14:05" today, "8/11 kl. 14:05" on an earlier day, "8/11 2025 kl. 14:05" in another year, in Danish time.</summary>
    private static string MeasuredAt(DateTimeOffset utc, DateTimeOffset now) =>
        LocalDay.Of(utc, Zone) == LocalDay.Of(now, Zone) ? Clock(utc)
        : LocalDay.Of(utc, Zone).Year == LocalDay.Of(now, Zone).Year ? DayAndTime(utc)
        : DayAndTime(utc).Replace(" kl.", $" {LocalDay.Of(utc, Zone).Year} kl.", StringComparison.Ordinal);

    private static string Clock(DateTimeOffset utc) => "kl. " + Da.Time(TimeZoneInfo.ConvertTime(utc, Zone));

    private static string DayAndTime(DateTimeOffset utc)
    {
        var local = TimeZoneInfo.ConvertTime(utc, Zone);
        return $"{local.Day}/{local.Month} kl. {Da.Time(local)}";
    }

    private static string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static string E(string text) => WebUtility.HtmlEncode(text);

    // Only what Safari 9 understands: no grid, no gap, no custom properties.
    private const string Css = """
        html { -webkit-text-size-adjust: 100%; }
        body { margin: 0; padding: 16px 20px 32px; background: #f9f9f7; color: #0b0b0b;
          font-family: -apple-system, 'Helvetica Neue', Helvetica, Arial, sans-serif; font-size: 17px; line-height: 1.4; }
        h1 { font-size: 28px; margin: 0; }
        h2 { font-size: 22px; margin: 0; }
        p { margin: 4px 0; }
        .top { margin-bottom: 12px; }
        .muted { color: #6f6d68; }
        .small { font-size: 14px; }
        .count { font-weight: 600; color: #0c7a0c; }
        .count-open { color: #b42c2c; }
        .card { background: #fff; border: 1px solid #e1e0d9; border-radius: 12px; padding: 16px 18px; margin: 0 0 16px; }
        .head { overflow: hidden; }
        .head h2 { float: left; }
        .head .badge { float: right; margin-top: 3px; }
        .badge { display: inline-block; padding: 2px 10px; border-radius: 999px; font-size: 14px; font-weight: 600; }
        .badge-normal { background: #e9f6e9; color: #0c7a0c; }
        .badge-observer { background: #fdf3dc; color: #8a5a00; }
        .badge-alarm { background: #fbe9e9; color: #b42c2c; }
        .badge-datamissing { background: #fdeee6; color: #a24a22; }
        .temps { margin: 8px 0; }
        .temp { display: inline-block; margin-right: 18px; }
        .hero { font-size: 44px; font-weight: 700; margin: 8px 0 0; }
        .compare { color: #52514e; }
        .sums { overflow: hidden; margin: 12px 0 4px; }
        .sum { float: left; width: 50%; }
        .sum-value { font-size: 24px; font-weight: 600; }
        .chart-title { margin-top: 12px; }
        .chart { position: relative; width: 100%; height: 0; }
        .chart svg { position: absolute; left: 0; top: 0; width: 100%; height: 100%; }
        .dash { display: inline-block; width: 22px; height: 0; border-top: 2px dashed #d4572a; vertical-align: middle; }
        .temp-key { display: inline-block; min-width: 34px; color: #b8461f; font-weight: 600; }
        .note { background: #eef4fc; border-radius: 8px; padding: 8px 12px; margin: 8px 0; }
        .note-warn { background: #fdf3dc; }
        .section { margin: 24px 0 10px; }
        .alert p { margin: 4px 0; }
        """;
}
