using System.Text.Json.Nodes;

namespace EnergyMonitor.FakeUpstreams;

/// <summary>
/// State of the fake Shelly Cloud: one H&amp;T room sensor ("Stue") that reports every half hour and is asleep
/// (offline) in between, as a battery sensor is. Guarded by <see cref="FakeState.Locked{T}"/>.
/// </summary>
public sealed class FakeShelly
{
    public const string AuthKey = "shelly-AUTH-KEY-do-not-log";
    public const string DeviceId = "e4b063f0a1b2";

    public double Temperature { get; set; } = 9.8;

    public double Humidity { get; set; } = 71;

    public int Battery { get; set; } = 87;

    /// <summary>Minutes between the sensor's reports; its last report is the latest whole multiple of this.</summary>
    public int ReportEveryMinutes { get; set; } = 30;

    /// <summary>Every call answers 503.</summary>
    public bool Down { get; set; }

    public int Calls { get; set; }

    /// <summary>The request bodies the fake received, so a test can see what the app asked for.</summary>
    public List<string> Bodies { get; } = [];

    public void Reset()
    {
        Temperature = 9.8;
        Humidity = 71;
        Battery = 87;
        ReportEveryMinutes = 30;
        Down = false;
    }

    public DateTimeOffset LastReport(DateTimeOffset now)
    {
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

                if (request.Query["auth_key"] != FakeShelly.AuthKey)
                {
                    return Results.Json(new { error = "UNAUTHORIZED" }, statusCode: 401);
                }

                var ids = (JsonNode.Parse(text)?["ids"] as JsonArray)?.Select(n => n?.GetValue<string>()).ToList() ?? [];
                var devices = new JsonArray();
                if (ids.Contains(FakeShelly.DeviceId))
                {
                    devices.Add(new JsonObject
                    {
                        ["id"] = FakeShelly.DeviceId,
                        ["type"] = "S3SN-0U12A",
                        ["code"] = "S3SN-0U12A",
                        ["gen"] = "G3",
                        ["online"] = 0,
                        ["status"] = new JsonObject
                        {
                            ["temperature:0"] = new JsonObject { ["id"] = 0, ["tC"] = fake.Temperature, ["tF"] = (fake.Temperature * 9 / 5) + 32 },
                            ["humidity:0"] = new JsonObject { ["id"] = 0, ["rh"] = fake.Humidity },
                            ["devicepower:0"] = new JsonObject
                            {
                                ["id"] = 0,
                                ["battery"] = new JsonObject { ["V"] = 5.6, ["percent"] = fake.Battery },
                                ["external"] = new JsonObject { ["present"] = false },
                            },
                            ["sys"] = new JsonObject { ["unixtime"] = fake.LastReport(state.Now()).ToUnixTimeSeconds() },
                        },
                        ["settings"] = new JsonObject { ["sys"] = new JsonObject { ["device"] = new JsonObject { ["name"] = "Stue" } } },
                    });
                }

                return Results.Json(devices);
            });
        });
    }
}
