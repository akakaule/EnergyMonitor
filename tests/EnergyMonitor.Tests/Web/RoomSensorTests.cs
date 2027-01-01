using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnergyMonitor.Core.Abstractions;
using EnergyMonitor.FakeUpstreams;
using EnergyMonitor.Web.HeatPump;
using EnergyMonitor.Web.RoomSensors;
using EnergyMonitor.Web.Storage;

namespace EnergyMonitor.Tests.Web;

public class RoomSensorTests : IAsyncLifetime
{
    private readonly AppFactory _app = new(roomSensors: true);

    public async ValueTask InitializeAsync() => await _app.SeedPropertiesAsync();

    public ValueTask DisposeAsync()
    {
        _app.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<HttpResponseMessage> SetSensorAsync(string? sensorId)
    {
        using var admin = _app.ClientFor(AppFactory.Admin);
        return await admin.PutAsJsonAsync("/api/admin/properties/sommerhus", new { name = "Sommerhus", meteringPointId = "", monitoringEnabled = true, roomSensorId = sensorId });
    }

    private async Task CollectAsync(TimeSpan after)
    {
        _app.Time.Advance(after);
        Assert.True(await _app.Get<RoomSensorCollector>().CollectAsync(default));
    }

    private async Task<JsonElement> HistoryAsync(int days)
    {
        using var client = _app.ClientFor(AppFactory.Viewer);
        return await client.GetJsonAsync($"/api/roomsensors/history/{FakeShelly.DeviceId}?days={days}");
    }

    [Fact]
    public async Task Collection_RecordsOnePointPerReport_AndTheLatestReading()
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();

        // The fake sensor reports every half hour: collections at 07:05, 07:20, 07:35 and 07:50 see its
        // reports of 07:00 and 07:30, and each is recorded once.
        await CollectAsync(TimeSpan.FromSeconds(1));
        await CollectAsync(TimeSpan.FromMinutes(15));
        _app.Fake.Locked(() => _app.Fake.Shelly.Temperature = 8.4);
        await CollectAsync(TimeSpan.FromMinutes(15));
        await CollectAsync(TimeSpan.FromMinutes(15));

        var history = await HistoryAsync(1);
        var temperatures = history.GetProperty("temperature").EnumerateArray().Select(p => p.GetProperty("value").GetDouble()).ToList();
        Assert.Equal([9.8, 8.4], temperatures);
        Assert.Equal(2, history.GetProperty("humidity").GetArrayLength());

        using var client = _app.ClientFor(AppFactory.Viewer);
        var status = await client.GetJsonAsync("/api/roomsensors");
        Assert.True(status.GetProperty("configured").GetBoolean());
        var sensor = Assert.Single(status.GetProperty("sensors").EnumerateArray().ToList());
        Assert.Equal(FakeShelly.DeviceId, sensor.GetProperty("id").GetString());
        Assert.Equal("sommerhus", sensor.GetProperty("propertyId").GetString());
        Assert.Equal("Stue", sensor.GetProperty("name").GetString());
        Assert.Equal(8.4, sensor.GetProperty("temperature").GetDouble());
        Assert.Equal(71, sensor.GetProperty("humidity").GetDouble());
        Assert.Equal(87, sensor.GetProperty("battery").GetInt32());
        var report = _app.Fake.Locked(() => _app.Fake.Shelly.LastReport(_app.Time.GetUtcNow()));
        Assert.Equal(report, sensor.GetProperty("measuredAtUtc").GetDateTimeOffset());
    }

    private async Task<JsonElement> SensorAsync()
    {
        using var client = _app.ClientFor(AppFactory.Viewer);
        return Assert.Single((await client.GetJsonAsync("/api/roomsensors")).GetProperty("sensors").EnumerateArray().ToList());
    }

    /// <summary>The points as stored, since the history endpoint averages those close together into one.</summary>
    private async Task<List<HeatPumpPoint>> StoredAsync()
    {
        var month = _app.Time.GetUtcNow().ToString("yyyyMM", CultureInfo.InvariantCulture);
        var rows = await _app.Get<ITableBackend>().QueryAsync("roomsensor", $"{FakeShelly.DeviceId}|{month}", null, null, null, default);
        return [.. rows.SelectMany(r => StoreJson.Read<HeatPumpHour>(r).Points)];
    }

    /// <summary>A sensor that reported at 06:00 and next will at 08:00; the first collection is at 07:05.</summary>
    private async Task<DateTimeOffset> SleepingSensorAsync(bool clockSet, int minutesAhead, bool ts, bool updated)
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        return _app.Fake.Locked(() =>
        {
            var fake = _app.Fake.Shelly;
            fake.ReportEveryMinutes = 120;
            fake.ClockSet = clockSet;
            fake.ClockAhead = TimeSpan.FromMinutes(minutesAhead);
            fake.CloudTs = ts;
            fake.CloudUpdated = updated;
            return fake.LastReport(_app.Time.GetUtcNow());
        });
    }

    [Theory]
    [InlineData(false, 0, true, false)] // reported before the sensor had fetched the time
    [InlineData(false, 0, false, true)]
    [InlineData(true, 0, false, false)] // only the sensor's clock
    [InlineData(true, 3, true, true)] // a clock a little ahead
    [InlineData(true, 75, true, true)] // a clock that is in the future at the first collection and past at the second
    [InlineData(true, 60 * 24, false, true)] // a clock a day ahead
    [InlineData(true, -60 * 24 * 800, true, false)] // a clock from years ago
    public async Task Report_IsRecordedOnce_AtItsOwnTime_HoweverOftenItIsRead(bool clockSet, int minutesAhead, bool ts, bool updated)
    {
        var report = await SleepingSensorAsync(clockSet, minutesAhead, ts, updated);

        for (var i = 0; i < 3; i++)
        {
            await CollectAsync(i == 0 ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(15));
            Assert.Equal(_app.Time.GetUtcNow(), (await _app.Get<RoomSensorStateService>().GetStatusAsync(default)).LastSuccessAtUtc);
            Assert.Equal(report, (await SensorAsync()).GetProperty("measuredAtUtc").GetDateTimeOffset());
        }

        Assert.Equal([new HeatPumpPoint(report.ToUnixTimeSeconds(), 9.8, 71)], await StoredAsync());
    }

    [Fact]
    public async Task ReportOverAYearOld_KeepsItsTime_WhenTheSensorsClockIsWrong()
    {
        var report = await SleepingSensorAsync(clockSet: true, minutesAhead: 60 * 24 * 365, ts: true, updated: true);
        _app.Fake.Locked(() => _app.Fake.Shelly.FixedReport = report);

        await CollectAsync(TimeSpan.FromDays(364));
        Assert.Equal(report, (await SensorAsync()).GetProperty("measuredAtUtc").GetDateTimeOffset());
        await CollectAsync(TimeSpan.FromDays(2));
        Assert.Equal(_app.Time.GetUtcNow(), (await _app.Get<RoomSensorStateService>().GetStatusAsync(default)).LastSuccessAtUtc);
        Assert.Equal(report, (await SensorAsync()).GetProperty("measuredAtUtc").GetDateTimeOffset());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 60 * 24)] // a clock a day ahead, and no time from the cloud
    public async Task ReadingWithoutAUsableTime_IsShownWithAnUnknownTime_AndNotRecorded(bool clockSet, int minutesAhead)
    {
        await SleepingSensorAsync(clockSet, minutesAhead, ts: false, updated: false);

        await CollectAsync(TimeSpan.FromSeconds(1));
        await CollectAsync(TimeSpan.FromMinutes(15));
        Assert.Equal(_app.Time.GetUtcNow(), (await _app.Get<RoomSensorStateService>().GetStatusAsync(default)).LastSuccessAtUtc);

        var sensor = await SensorAsync();
        Assert.Equal(9.8, sensor.GetProperty("temperature").GetDouble());
        Assert.Equal(JsonValueKind.Null, sensor.GetProperty("measuredAtUtc").ValueKind);
        Assert.Empty(await StoredAsync());

        using var client = _app.ClientFor(AppFactory.Viewer);
        var room = (await client.GetJsonAsync("/api/properties"))[1].GetProperty("room");
        Assert.Equal(9.8, room.GetProperty("celsius").GetDouble());
        Assert.Equal(JsonValueKind.Null, room.GetProperty("measuredAtUtc").ValueKind);
    }

    [Fact]
    public async Task Collection_AsksOnlyForTheSensorsOfProperties_AndNotAtAllWithoutOne()
    {
        await CollectAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, _app.Fake.Locked(() => _app.Fake.Shelly.Calls));

        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        await CollectAsync(TimeSpan.FromMinutes(15));

        var body = JsonDocument.Parse(_app.Fake.Locked(() => _app.Fake.Shelly.Bodies.Single())).RootElement;
        Assert.Equal([FakeShelly.DeviceId], body.GetProperty("ids").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("status", body.GetProperty("select").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Overview_ShowsTheRoomSensorsLatestReading_OnlyForItsProperty()
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        await CollectAsync(TimeSpan.FromSeconds(1));

        using var client = _app.ClientFor(AppFactory.Viewer);
        var list = await client.GetJsonAsync("/api/properties");

        var room = list[1].GetProperty("room");
        Assert.Equal(9.8, room.GetProperty("celsius").GetDouble());
        Assert.Equal(71, room.GetProperty("humidity").GetDouble());
        var report = _app.Fake.Locked(() => _app.Fake.Shelly.LastReport(_app.Time.GetUtcNow()));
        Assert.Equal(report, room.GetProperty("measuredAtUtc").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("room").ValueKind); // Hjem has no sensor
    }

    [Fact]
    public async Task Failure_KeepsTheLastReading_AndIsReported()
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        await CollectAsync(TimeSpan.FromSeconds(1));
        _app.Fake.Locked(() => _app.Fake.Shelly.Down = true);
        await CollectAsync(TimeSpan.FromMinutes(15));

        using var client = _app.ClientFor(AppFactory.Viewer);
        var status = await client.GetJsonAsync("/api/roomsensors");
        Assert.Equal(ShellyException.Error, status.GetProperty("lastError").GetString());
        Assert.Equal(9.8, status.GetProperty("sensors")[0].GetProperty("temperature").GetDouble());
    }

    [Fact]
    public async Task RejectedKey_IsAShortCode_AndTheKeyIsNeverLogged()
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        _app.Get<Microsoft.Extensions.Options.IOptionsMonitor<ShellyOptions>>().CurrentValue.AuthKey = "wrong-key";
        await CollectAsync(TimeSpan.FromSeconds(1));
        _app.Get<Microsoft.Extensions.Options.IOptionsMonitor<ShellyOptions>>().CurrentValue.AuthKey = FakeShelly.AuthKey;
        await CollectAsync(TimeSpan.FromMinutes(15));

        var status = await _app.Get<RoomSensorStateService>().GetStatusAsync(default);
        Assert.Null(status.LastError);
        Assert.DoesNotContain(FakeShelly.AuthKey, _app.Logs.Text, StringComparison.Ordinal);
        Assert.Contains(ShellyException.KeyRejected, _app.Logs.Text, StringComparison.Ordinal);
    }

    private ShellyOptions Options => _app.Get<Microsoft.Extensions.Options.IOptionsMonitor<ShellyOptions>>().CurrentValue;

    /// <summary>A sensor in each house; <paramref name="homeKey"/> is Hjem's own key, and the shared key only reaches Sommerhus.</summary>
    private async Task TwoHousesAsync(string? homeKey, string? homeServer = null)
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        var store = _app.Get<IPropertyStore>();
        await store.UpsertAsync((await store.GetAsync("hjem", default))! with { RoomSensorId = FakeShelly.SecondDeviceId }, default);
        Options.Properties.Clear(); // a developer's user secrets may hold a real one
        if (homeKey is not null)
        {
            Options.Properties["hjem"] = new ShellyKeyOptions { AuthKey = homeKey, ServerUri = homeServer };
        }
    }

    /// <summary>Each property's temperature and error code, as the browser gets them.</summary>
    private async Task<Dictionary<string, (double? Temperature, string? Error)>> HousesAsync()
    {
        using var client = _app.ClientFor(AppFactory.Viewer);
        var json = await client.GetJsonAsync("/api/roomsensors");
        Assert.DoesNotContain("KEY", json.GetRawText(), StringComparison.Ordinal);
        return json.GetProperty("sensors").EnumerateArray().ToDictionary(
            s => s.GetProperty("propertyId").GetString()!,
            s => (s.GetProperty("temperature").ValueKind == JsonValueKind.Null ? (double?)null : s.GetProperty("temperature").GetDouble(), s.GetProperty("error").GetString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://fake/shelly/")]
    public async Task EachHouse_IsReadWithItsOwnKey_ASecondApart(string? homeServer)
    {
        await TwoHousesAsync(FakeShelly.SecondAuthKey, homeServer);
        await CollectAsync(TimeSpan.FromSeconds(1));

        var houses = await HousesAsync();
        Assert.Equal((9.8, null), houses["hjem"]);
        Assert.Equal((9.8, null), houses["sommerhus"]);
        var asked = _app.Fake.Locked(() => _app.Fake.Shelly.Bodies.Select(b => JsonDocument.Parse(b).RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetString()).Single()).Order().ToList());
        Assert.Equal([FakeShelly.DeviceId, FakeShelly.SecondDeviceId], asked);
        Assert.Equal([TimeSpan.FromSeconds(1.1)], _app.Delayer.Delays);
        Assert.Contains("2 of 2 sensor(s) read", _app.Logs.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, ShellyException.NoOwnKey)]
    [InlineData(" ", ShellyException.NoOwnKey)]
    [InlineData("wrong-KEY", ShellyException.KeyRejected)]
    [InlineData(FakeShelly.AuthKey, ShellyException.DeviceNotReturned)] // the other house's key
    public async Task HouseWithoutAWorkingKey_SaysWhy_AndTheOtherIsStillRead(string? homeKey, string expected)
    {
        await TwoHousesAsync(homeKey);
        await CollectAsync(TimeSpan.FromSeconds(1));

        var houses = await HousesAsync();
        Assert.Equal((null, expected), houses["hjem"]);
        Assert.Equal((9.8, null), houses["sommerhus"]);
        var status = await _app.Get<RoomSensorStateService>().GetStatusAsync(default);
        Assert.Null(status.LastError);
        Assert.Equal(_app.Time.GetUtcNow(), status.LastSuccessAtUtc);
        Assert.Contains($"Room sensor of hjem was not read ({expected})", _app.Logs.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Room sensor of sommerhus was not read", _app.Logs.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("KEY", _app.Logs.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedKeyRefused_DoesNotStopTheHouseWithItsOwnKey_AndKeepsTheLastReading()
    {
        await TwoHousesAsync(FakeShelly.SecondAuthKey);
        await CollectAsync(TimeSpan.FromSeconds(1));
        _app.Fake.Locked(() =>
        {
            _app.Fake.Shelly.RejectedKeys.Add(FakeShelly.AuthKey);
            return _app.Fake.Shelly.Temperature = 21.3;
        });
        await CollectAsync(TimeSpan.FromMinutes(30));

        var houses = await HousesAsync();
        Assert.Equal((21.3, null), houses["hjem"]);
        Assert.Equal((9.8, ShellyException.KeyRejected), houses["sommerhus"]);

        _app.Fake.Locked(() => _app.Fake.Shelly.RejectedKeys.Remove(FakeShelly.AuthKey));
        await CollectAsync(TimeSpan.FromMinutes(30));
        Assert.Equal((21.3, null), (await HousesAsync())["sommerhus"]);
    }

    [Fact]
    public async Task OnlyAnOwnKey_ReadsThatHouse_AndTheOtherHasNone()
    {
        await TwoHousesAsync(FakeShelly.SecondAuthKey);
        Options.AuthKey = null;
        await CollectAsync(TimeSpan.FromSeconds(1));

        var houses = await HousesAsync();
        Assert.Equal((9.8, null), houses["hjem"]);
        Assert.Equal((null, ShellyException.NotConfigured), houses["sommerhus"]);
    }

    [Fact]
    public async Task NoKeyAtAll_IsSaidForBothHouses_WithoutACall()
    {
        await TwoHousesAsync(null);
        Options.AuthKey = null;
        await CollectAsync(TimeSpan.FromSeconds(1));

        var houses = await HousesAsync();
        Assert.Equal((null, ShellyException.NotConfigured), houses["hjem"]);
        Assert.Equal((null, ShellyException.NotConfigured), houses["sommerhus"]);
        Assert.Equal(0, _app.Fake.Locked(() => _app.Fake.Shelly.Calls));
        Assert.Equal(ShellyException.NotConfigured, (await _app.Get<RoomSensorStateService>().GetStatusAsync(default)).LastError);
    }

    [Fact]
    public async Task OwnServer_IsUsedForThatHouseOnly()
    {
        await TwoHousesAsync(FakeShelly.SecondAuthKey, "http://fake/not-shelly");
        await CollectAsync(TimeSpan.FromSeconds(1));

        var houses = await HousesAsync();
        Assert.Equal((null, ShellyException.Error), houses["hjem"]);
        Assert.Equal((9.8, null), houses["sommerhus"]);
    }

    [Fact]
    public async Task ACollectionRightAfterAnother_AlsoKeepsToOneRequestASecond()
    {
        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        await CollectAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(_app.Delayer.Delays);
        await CollectAsync(TimeSpan.FromSeconds(0.5));
        Assert.Equal([TimeSpan.FromSeconds(0.6)], _app.Delayer.Delays);
        await CollectAsync(TimeSpan.FromSeconds(2));
        Assert.Single(_app.Delayer.Delays);
    }

    [Fact]
    public async Task SensorLinkedToBothHouses_IsReadWithTheKeyThatReachesIt()
    {
        await TwoHousesAsync(FakeShelly.SecondAuthKey);
        var store = _app.Get<IPropertyStore>();
        await store.UpsertAsync((await store.GetAsync("hjem", default))! with { RoomSensorId = FakeShelly.DeviceId }, default);
        await CollectAsync(TimeSpan.FromSeconds(1));

        var houses = await HousesAsync();
        Assert.Equal((9.8, null), houses["hjem"]);
        Assert.Equal((9.8, null), houses["sommerhus"]);
    }

    [Fact]
    public void OwnKey_ComesFromSettingsNamedAfterTheProperty()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
        configuration["Shelly:AuthKey"] = "shared";
        configuration["Shelly:Properties:HJEM:AuthKey"] = "own";
        var options = new ShellyOptions();
        Microsoft.Extensions.Configuration.ConfigurationBinder.Bind(configuration.GetSection("Shelly"), options);
        Assert.Equal("shared", options.AuthKey);
        Assert.Equal("own", options.Properties["hjem"].AuthKey);
    }

    [Fact]
    public async Task StatusStoredByAnOlderVersion_IsStillRead()
    {
        await _app.Get<IStateStore>().SetAsync("roomsensor|status", """{"consecutiveFailures":0,"sensors":[{"deviceId":"e4b063f0a1b2","temperatureC":7.5,"online":false}]}""", default);
        await TwoHousesAsync(null);

        var houses = await HousesAsync();
        Assert.Equal((7.5, null), houses["sommerhus"]);
        Assert.Equal((null, null), houses["hjem"]);
    }

    [Fact]
    public async Task Property_TakesASensorId_KeepsItWhenNotSent_AndClearsItWhenEmpty()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await SetSensorAsync("not a/valid id")).StatusCode);

        (await SetSensorAsync($" {FakeShelly.DeviceId} ")).EnsureSuccessStatusCode();
        Assert.Equal(FakeShelly.DeviceId, (await _app.Get<IPropertyStore>().GetAsync("sommerhus", default))!.RoomSensorId);

        (await SetSensorAsync(null)).EnsureSuccessStatusCode();
        Assert.Equal(FakeShelly.DeviceId, (await _app.Get<IPropertyStore>().GetAsync("sommerhus", default))!.RoomSensorId);

        using var client = _app.ClientFor(AppFactory.Viewer);
        var list = await client.GetJsonAsync("/api/properties");
        Assert.Equal(FakeShelly.DeviceId, list[1].GetProperty("roomSensorId").GetString());

        (await SetSensorAsync("")).EnsureSuccessStatusCode();
        Assert.Null((await _app.Get<IPropertyStore>().GetAsync("sommerhus", default))!.RoomSensorId);
    }

    [Fact]
    public async Task History_IsOnlyForSensorsOfProperties_AndValidatesDays()
    {
        using var client = _app.ClientFor(AppFactory.Viewer);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/roomsensors/history/{FakeShelly.DeviceId}")).StatusCode);

        (await SetSensorAsync(FakeShelly.DeviceId)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/roomsensors/history/{FakeShelly.DeviceId}?days=365")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/roomsensors/history/{FakeShelly.DeviceId}?days=0")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _app.ClientFor(AppFactory.Viewer).PostAsync("/api/admin/roomsensors/collect", null)).StatusCode);
    }

    [Fact]
    public async Task Disabled_HasNoEndpoints_AndTheFeatureIsOff()
    {
        using var app = new AppFactory();
        using var client = app.ClientFor(AppFactory.Viewer);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/roomsensors")).StatusCode);
        Assert.False((await client.GetJsonAsync("/api/features")).GetProperty("roomSensor").GetBoolean());
        Assert.False(await app.Get<RoomSensorCollector>().CollectAsync(default));
    }

    [Theory]
    [InlineData("shelly-103-eu.shelly.cloud", "https://shelly-103-eu.shelly.cloud/")]
    [InlineData("https://shelly-103-eu.shelly.cloud/", "https://shelly-103-eu.shelly.cloud/")]
    [InlineData("http://fake/shelly", "http://fake/shelly/")]
    [InlineData("", null)]
    [InlineData("ftp://shelly.cloud", null)]
    [InlineData("https://shelly.cloud/?x=1", null)]
    public void ServerAddress_AcceptsAHostWithOrWithoutScheme(string setting, string? expected) =>
        Assert.Equal(expected, ShellyClient.ServerAddress(setting)?.ToString());
}
