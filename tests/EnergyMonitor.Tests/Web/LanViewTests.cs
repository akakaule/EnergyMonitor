using System.Globalization;
using System.Net;
using EnergyMonitor.FakeUpstreams;
using EnergyMonitor.Web.Api;
using EnergyMonitor.Web.Auth;
using EnergyMonitor.Web.HeatPump;
using EnergyMonitor.Web.Lan;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;

namespace EnergyMonitor.Tests.Web;

/// <summary>
/// The read-only page for tablets on the home network. Requests on the LAN port reach that page and nothing
/// else, so the network cannot change settings or the heat pump; the tailnet port is unchanged.
/// </summary>
public class LanViewTests : IAsyncLifetime
{
    private const int LanPort = 8090;
    private readonly AppFactory _app = new(local: true, lanPort: LanPort);

    public async ValueTask InitializeAsync()
    {
        _app.Fake.DayFactors[(FakeState.Sommerhus, new DateOnly(2026, 11, 6))] = 0.15;
        await _app.SeedPropertiesAsync();
        await _app.SyncAsync();
    }

    public ValueTask DisposeAsync()
    {
        _app.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Page_ShowsEveryProperty_AndTheOpenAlarms_WithoutScript()
    {
        var context = await SendAsync("GET", LanView.Path);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.StartsWith("text/html", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        var html = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.Contains("Hjem", html);
        Assert.Contains("Sommerhus", html);
        Assert.Contains("kWh", html);
        Assert.Contains("<strong>Sommerhus</strong>", html); // the open alarm, under its property
        Assert.Contains($"http-equiv=\"refresh\" content=\"{LanView.RefreshSeconds}\"", html);
        Assert.DoesNotContain("<script", html);
    }

    [Theory]
    [InlineData(null, "ukendt tidspunkt")]
    [InlineData("2026-11-07T15:00:00Z", "7/11 kl. 16:00")]
    [InlineData("2025-11-07T15:00:00Z", "7/11 2025 kl. 16:00")]
    public void Page_SaysWhenARoomReadingWasMeasured(string? measuredAt, string shown)
    {
        var property = new PropertyDto(
            "sommerhus", "Sommerhus", true, true, "…0028", "Normal", "Normal", false, null, null, null, null, null, null,
            [], false, null, null, 0, [], null, null, true, null, false, null, null, "e4b063f0a1b2",
            new TemperatureDto(20.7, measuredAt is null ? null : DateTimeOffset.Parse(measuredAt, CultureInfo.InvariantCulture), 38.9));

        var html = LanView.Render([property], [], AppFactory.Start);

        Assert.Contains("Rum <strong>20,7", html);
        Assert.Contains($"· {shown}<", html);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("false", null)]
    [InlineData("true", "http://127.0.0.1:8080;http://0.0.0.0:8090")]
    public void TheLanPort_IsOpenedOnlyWhenEnabled(string? enabled, string? urls) =>
        Assert.Equal(urls, LanView.ListenUrls(Settings(enabled, "8090", "http://127.0.0.1:8080")));

    [Theory]
    [InlineData(null, "http://127.0.0.1:8080")] // the port would be open without the guard
    [InlineData("8090", null)]
    public void Enabled_WithoutAPortOrTheAppsOwnAddress_DoesNotStart(string? port, string? urls) =>
        Assert.Throws<InvalidOperationException>(() => LanView.ListenUrls(Settings("true", port, urls)));

    private static IConfiguration Settings(string? enabled, string? port, string? urls) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lan:Enabled"] = enabled, ["Lan:Port"] = port, ["urls"] = urls })
            .Build();

    [Fact]
    public async Task Root_RedirectsToThePage()
    {
        var context = await SendAsync("GET", "/");

        Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
        Assert.Equal(LanView.Path, context.Response.Headers.Location.ToString());
    }

    [Theory]
    [InlineData("/api/properties")]
    [InlineData("/api/me")]
    [InlineData("/api/admin/settings/notifications")]
    [InlineData("/api/heatpump")]
    [InlineData("/mcp")]
    [InlineData("/index.html")]
    [InlineData("/sw.js")]
    [InlineData("/health")]
    public async Task EverythingElse_IsNotFound_OnTheLanPort(string path)
    {
        var context = await SendAsync("GET", path);

        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/admin/sync")]
    [InlineData("PUT", "/api/properties/sommerhus/visit")]
    [InlineData("POST", "/mcp")]
    [InlineData("POST", LanView.Path)]
    public async Task NoChange_IsAccepted_OnTheLanPort(string method, string path)
    {
        var context = await SendAsync(method, path, c => c.Request.Headers[AuthSetup.CsrfHeader] = AuthSetup.CsrfValue);

        Assert.Equal(StatusCodes.Status405MethodNotAllowed, context.Response.StatusCode);
    }

    [Fact]
    public async Task TheTailnetPort_StillServesTheApi_AndThePage()
    {
        using var client = _app.ClientFor(null);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/properties")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(LanView.Path)).StatusCode);
    }

    [Fact]
    public async Task Page_ShowsTheMeanIndoorTemperature_UnderEachDay()
    {
        using var app = new AppFactory(local: true, heatpump: true, lanPort: LanPort);
        await app.SeedPropertiesAsync();
        await app.SyncAsync();
        await app.LinkHeatPumpAsync();
        var start = AppFactory.Start.AddDays(-20);
        await app.Get<HeatPumpStore>().UpsertAsync(
            FakeSensibo.DeviceId,
            [.. Enumerable.Range(0, 20 * 24 * 4).Select(i => new HeatPumpPoint(start.AddMinutes(15 * i).ToUnixTimeSeconds(), 19.5, 50))],
            default);
        using var client = app.ClientFor(null);

        var html = await client.GetStringAsync(LanView.Path);

        Assert.Contains("Gennemsnitlig temperatur pr. døgn fra varmepumpen", html);
        Assert.Contains(">19,5°</text>", html);
    }

    private Task<HttpContext> SendAsync(string method, string path, Action<HttpContext>? configure = null) =>
        _app.Server.SendAsync(c =>
        {
            c.Connection.LocalPort = LanPort;
            c.Request.Method = method;
            c.Request.Scheme = "http";
            c.Request.Host = new HostString("localhost");
            c.Request.Path = path;
            configure?.Invoke(c);
        });
}
