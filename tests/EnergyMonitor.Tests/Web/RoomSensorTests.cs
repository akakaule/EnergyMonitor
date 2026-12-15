using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EnergyMonitor.Core.Abstractions;
using EnergyMonitor.FakeUpstreams;
using EnergyMonitor.Web.RoomSensors;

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
