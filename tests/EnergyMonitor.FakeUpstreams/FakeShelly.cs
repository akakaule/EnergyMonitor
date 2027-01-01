using System.Globalization;
using System.Text.Json.Nodes;

namespace EnergyMonitor.FakeUpstreams;

/// <summary>
/// State of the fake Shelly Cloud: two H&amp;T room sensors under a key each ("Stue" and "Entré") that report every half
/// hour and are asleep (offline) in between, as a battery sensor is. As the cloud does, it leaves a device that the key
/// gives no access to out of its answer, without an error. Guarded by <see cref="FakeState.Locked{T}"/>.
/// </summary>
public sealed class FakeShelly
{
    public const string AuthKey = "shelly-AUTH-KEY-do-not-log";
    public const string DeviceId = "e4b063f0a1b2";
    public const string SecondAuthKey = "shelly-SECOND-KEY-do-not-log";
    public const string SecondDeviceId = "e4b063f0c3d4";

    private static readonly Dictionary<string, (string DeviceId, string Name)> Devices = new()
    {
        [AuthKey] = (DeviceId, "Stue"),
        [SecondAuthKey] = (SecondDeviceId, "Entré"),
    };

    public double Temperature { get; set; } = 9.8;

    public double Humidity { get; set; } = 71;

    public int Battery { get; set; } = 87;

    /// <summary>Minutes between the sensor's reports; its last report is the latest whole multiple of this.</summary>
    public int ReportEveryMinutes { get; set; } = 30;

    /// <summary>
    /// The sensor's clock was set when it reported. False: it reported seconds after waking, before it had fetched
    /// the time, and its <c>sys.unixtime</c> is null.
    /// </summary>
    public bool ClockSet { get; set; } = true;

    /// <summary>How far the sensor's clock is ahead of the true time.</summary>
    public TimeSpan ClockAhead { get; set; }

    /// <summary>The stored status has the cloud's own time of the report as <c>ts</c>, in unix seconds.</summary>
    public bool CloudTs { get; set; } = true;

    /// <summary>The stored status has the cloud's own time of the report as <c>_updated</c>, a text in UTC.</summary>
    public bool CloudUpdated { get; set; } = true;

    /// <summary>The time of the sensor's last report when it has stopped reporting.</summary>
    public DateTimeOffset? FixedReport { get; set; }

    /// <summary>Every call answers 503.</summary>
    public bool Down { get; set; }

    /// <summary>Keys that are no longer valid, as after a change of the account's password.</summary>
    public HashSet<string> RejectedKeys { get; } = [];

    public int Calls { get; set; }

    /// <summary>The request bodies the fake received, so a test can see what the app asked for.</summary>
    public List<string> Bodies { get; } = [];

    public void Reset()
    {
        Temperature = 9.8;
        Humidity = 71;
        Battery = 87;
        ReportEveryMinutes = 30;
        FixedReport = null;
        ClockSet = true;
        ClockAhead = TimeSpan.Zero;
        CloudTs = true;
        CloudUpdated = true;
        Down = false;
        RejectedKeys.Clear();
    }

    /// <summary>The device that <paramref name="key"/> gives access to; null when the key is not valid.</summary>
    public (string DeviceId, string Name)? DeviceOf(string? key) =>
        key is not null && !RejectedKeys.Contains(key) && Devices.TryGetValue(key, out var device) ? device : null;

    public DateTimeOffset LastReport(DateTimeOffset now)
    {
        if (FixedReport is { } stopped)
        {
            return stopped;
        }

        var every = TimeSpan.FromMinutes(ReportEveryMinutes).Ticks;
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % every), TimeSpan.Zero);
    }
}

public static class FakeShellyApp
{
    public static void MapFakeShelly(this WebApplication app)
    {
        app.MapPost("/shelly/v2/devices/api/get", async (HttpRequest request, FakeState state) =>
        {
            using var reader = new StreamReader(request.Body);
            var text = await reader.ReadToEndAsync();
            return state.Locked(() =>
            {
                var fake = state.Shelly;
                fake.Calls++;
                fake.Bodies.Add(text);
                if (fake.Down)
                {
                    return Results.StatusCode(503);
                }

                if (fake.DeviceOf(request.Query["auth_key"]) is not { } device)
                {
                    return Results.Json(new { error = "UNAUTHORIZED" }, statusCode: 401);
                }

                var report = fake.LastReport(state.Now());
                var ids = (JsonNode.Parse(text)?["ids"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
                var devices = new JsonArray();
                if (ids.Contains(device.DeviceId))
                {
                    var status = new JsonObject
                    {
                        ["temperature:0"] = new JsonObject { ["id"] = 0, ["tC"] = fake.Temperature, ["tF"] = (fake.Temperature * 9 / 5) + 32 },
                        ["humidity:0"] = new JsonObject { ["id"] = 0, ["rh"] = fake.Humidity },
                        ["devicepower:0"] = new JsonObject
                        {
                            ["id"] = 0,
                            ["battery"] = new JsonObject { ["V"] = 5.6, ["percent"] = fake.Battery },
                            ["external"] = new JsonObject { ["present"] = false },
                        },
                        ["sys"] = new JsonObject { ["unixtime"] = fake.ClockSet ? (report + fake.ClockAhead).ToUnixTimeSeconds() : null },
                    };
                    if (fake.CloudTs)
                    {
                        status["ts"] = report.ToUnixTimeSeconds() + 0.44;
                    }

                    if (fake.CloudUpdated)
                    {
                        status["_updated"] = report.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    }

                    // As the cloud does: with a pick, only the named fields of the status are sent.
                    if (JsonNode.Parse(text)?["pick"]?["status"] is JsonArray pick)
                    {
                        var picked = pick.Select(n => n?.GetValue<string>()).ToHashSet();
                        foreach (var field in status.Select(f => f.Key).Where(k => !picked.Contains(k)).ToList())
                        {
                            status.Remove(field);
                        }
                    }

                    devices.Add(new JsonObject
                    {
                        ["id"] = device.DeviceId,
                        ["type"] = "S3SN-0U12A",
                        ["code"] = "S3SN-0U12A",
                        ["gen"] = "G3",
                        ["online"] = 0,
                        ["status"] = status,
                        ["settings"] = new JsonObject { ["sys"] = new JsonObject { ["device"] = new JsonObject { ["name"] = device.Name } } },
                    });
                }

                return Results.Json(devices);
            });
        });
    }
}
