using System.Globalization;
using System.Net;
using System.Text.Json;
using EnergyMonitor.Web.Eloverblik;
using Microsoft.Extensions.Options;

namespace EnergyMonitor.Web.RoomSensors;

public sealed class ShellyOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// The account's Shelly Cloud server, shown next to the authorization key in the Shelly app
    /// (User settings → Authorization cloud key), e.g. <c>shelly-103-eu.shelly.cloud</c>. It can change.
    /// </summary>
    public string? ServerUri { get; set; }

    /// <summary>The Shelly Cloud authorization key. Key Vault secret <c>Shelly--AuthKey</c>; never sent to the browser.</summary>
    public string? AuthKey { get; set; }

    /// <summary>How often the room sensors are read.</summary>
    public int IntervalMinutes { get; set; } = 15;
}

/// <summary>A room sensor's latest reading as Shelly Cloud holds it.</summary>
/// <param name="MeasuredAtUtc">When the sensor sent it. A battery sensor sleeps between readings, so this can be hours old.</param>
/// <param name="Online">Shelly Cloud's flag; a sleeping battery sensor is usually reported offline.</param>
public sealed record RoomSensorReading(
    string DeviceId,
    string? Name,
    double? TemperatureC,
    double? Humidity,
    int? BatteryPercent,
    DateTimeOffset? MeasuredAtUtc,
    bool Online);

/// <summary>A failed Shelly Cloud call, with a short code that is safe to store, show and send to the browser.</summary>
public sealed class ShellyException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public const string NotConfigured = "shelly_not_configured";
    public const string KeyRejected = "shelly_key_rejected";
    public const string Unreachable = "shelly_unreachable";
    public const string Timeout = "shelly_timeout";
    public const string RateLimited = "shelly_rate_limited";
    public const string Error = "shelly_error";

    public string Code { get; } = code;

    public static string CodeFor(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => KeyRejected,
        HttpStatusCode.TooManyRequests => RateLimited,
        _ => Error,
    };
}

/// <summary>
/// Reads sensors through the Shelly Cloud Control API (<c>POST /v2/devices/api/get</c>). The cloud takes the
/// key in the query string, so this client writes no request logs, and traces redact the query.
/// </summary>
public sealed class ShellyClient(IHttpClientFactory httpClientFactory, IOptionsMonitor<ShellyOptions> options, IDelayer delayer, TimeProvider time)
{
    public const string HttpClientName = "shelly";

    /// <summary>The cloud answers at most this many devices per request, and one request a second.</summary>
    public const int DevicesPerRequest = 10;

    private static readonly string[] Select = ["status", "settings"];

    // sys holds the device's clock as of its last report; the cloud keeps a sleeping sensor's last status.
    private static readonly object Pick = new
    {
        status = new[] { "temperature:0", "humidity:0", "devicepower:0", "sys" },
        settings = new[] { "sys" },
    };

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(options.CurrentValue.AuthKey) && ServerAddress(options.CurrentValue.ServerUri) is not null;

    /// <summary>The server as a base address (https unless the setting names a scheme); null when it is not a server address.</summary>
    public static Uri? ServerAddress(string? serverUri)
    {
        var text = serverUri?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            ? new Uri(uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/")
            : null;
    }

    /// <summary>The latest reading of each of <paramref name="deviceIds"/> that Shelly Cloud knows.</summary>
    public async Task<IReadOnlyList<RoomSensorReading>> ReadAsync(IReadOnlyList<string> deviceIds, CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (string.IsNullOrWhiteSpace(o.AuthKey) || ServerAddress(o.ServerUri) is not { } server)
        {
            throw new ShellyException(ShellyException.NotConfigured, "Shelly Cloud is not configured.");
        }

        var readings = new List<RoomSensorReading>();
        var chunks = deviceIds.Distinct(StringComparer.Ordinal).Chunk(DevicesPerRequest).ToList();
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i > 0)
            {
                await delayer.DelayAsync(TimeSpan.FromSeconds(1.1), ct);
            }

            readings.AddRange(await ReadChunkAsync(server, o.AuthKey.Trim(), chunks[i], ct));
        }

        return readings;
    }

    private async Task<IEnumerable<RoomSensorReading>> ReadChunkAsync(Uri server, string authKey, string[] ids, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { ids, select = Select, pick = Pick });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server, "v2/devices/api/get?auth_key=" + Uri.EscapeDataString(authKey)))
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };

        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new ShellyException(ShellyException.CodeFor(response.StatusCode), $"Shelly Cloud answered {(int)response.StatusCode}.");
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            if (json.RootElement.ValueKind != JsonValueKind.Array)
            {
                // An error in a 200, as the older API sends: {"isok":false,...} or {"error":...}.
                throw new ShellyException(ShellyException.Error, "Shelly Cloud sent an error instead of devices.");
            }

            var now = time.GetUtcNow();
            return [.. json.RootElement.EnumerateArray().Select(d => ToReading(d, now)).OfType<RoomSensorReading>()];
        }
        catch (HttpRequestException ex)
        {
            throw new ShellyException(ShellyException.Unreachable, "Shelly Cloud could not be reached.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ShellyException(ShellyException.Timeout, "Shelly Cloud did not answer in time.", ex);
        }
        catch (JsonException ex)
        {
            throw new ShellyException(ShellyException.Error, "Shelly Cloud sent an unreadable answer.", ex);
        }
    }

    private static RoomSensorReading? ToReading(JsonElement device, DateTimeOffset now)
    {
        if (device.ValueKind != JsonValueKind.Object || String(device, "id") is not { Length: > 0 } id)
        {
            return null;
        }

        var status = Child(device, "status");
        var temperature = Number(Child(status, "temperature:0"), "tC");
        var humidity = Number(Child(status, "humidity:0"), "rh");
        var battery = Number(Child(Child(status, "devicepower:0"), "battery"), "percent");
        var name = String(Child(Child(Child(device, "settings"), "sys"), "device"), "name");
        var online = Child(device, "online") is { } flag && (flag.ValueKind == JsonValueKind.True || (flag.ValueKind == JsonValueKind.Number && flag.GetDouble() != 0));
        return new RoomSensorReading(
            id,
            string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            temperature,
            humidity is null ? null : Math.Clamp(humidity.Value, 0, 100),
            battery is null ? null : (int)Math.Round(Math.Clamp(battery.Value, 0, 100)),
            temperature is null && humidity is null ? null : MeasuredAt(status, now),
            online);
    }

    /// <summary>
    /// When the sensor last reported: the device clock in its last status (<c>sys.unixtime</c>), else the
    /// cloud's own update time, else now. A time in the future, or over a year back, is a wrong clock: now.
    /// </summary>
    private static DateTimeOffset MeasuredAt(JsonElement? status, DateTimeOffset now)
    {
        DateTimeOffset? reported = null;
        if (Number(Child(status, "sys"), "unixtime") is { } unix && unix > 0)
        {
            reported = DateTimeOffset.FromUnixTimeSeconds((long)unix);
        }
        else if (String(status, "_updated") is { } updated
            && DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            reported = parsed;
        }

        return reported is { } at && at <= now.AddMinutes(5) && at >= now.AddYears(-1) ? (at <= now ? at : now) : now;
    }

    private static JsonElement? Child(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) ? value : null;

    private static double? Number(JsonElement? element, string name) =>
        Child(element, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static string? String(JsonElement? element, string name) =>
        Child(element, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
}
