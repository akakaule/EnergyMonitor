using System.Net;
using System.Text.Json;
using EnergyMonitor.Core.Abstractions;
using EnergyMonitor.Web.Auth;
using EnergyMonitor.Web.HeatPump;
using EnergyMonitor.Web.Storage;
using Microsoft.Extensions.Options;

namespace EnergyMonitor.Web.RoomSensors;

/// <summary>Recorded room sensor readings, in the <c>roomsensor</c> table, one point per report of a sensor.</summary>
public sealed class RoomSensorStore(ITableBackend tables) : ReadingStore(tables, "roomsensor");

/// <summary>What the last collection found, kept across restarts. <see cref="Sensors"/> survive a failed collection.</summary>
/// <param name="LastError">Why nothing could be read; null when Shelly Cloud answered for at least one property.</param>
/// <param name="Errors">Why a sensor was not read in the last collection, by device id.</param>
public sealed record RoomSensorStatus(
    DateTimeOffset? LastSuccessAtUtc,
    DateTimeOffset? LastAttemptAtUtc,
    string? LastError,
    int ConsecutiveFailures,
    IReadOnlyList<RoomSensorReading> Sensors,
    IReadOnlyDictionary<string, string>? Errors = null)
{
    public static readonly RoomSensorStatus Empty = new(null, null, null, 0, []);
}

/// <summary>The collector's status and its slot, in the state table.</summary>
public sealed class RoomSensorStateService(IStateStore state)
{
    private const string StatusKey = "roomsensor|status";
    private const string SlotKey = "roomsensor|slot";

    public async Task<RoomSensorStatus> GetStatusAsync(CancellationToken ct) =>
        await state.GetAsync(StatusKey, ct) is { } json ? JsonSerializer.Deserialize<RoomSensorStatus>(json, StoreJson.Options) ?? RoomSensorStatus.Empty : RoomSensorStatus.Empty;

    public Task SetStatusAsync(RoomSensorStatus status, CancellationToken ct) =>
        state.SetAsync(StatusKey, StoreJson.Write(status), ct);

    /// <summary>Records <paramref name="slotStartUtc"/> as run and returns true, unless it (or a later one) already was.</summary>
    public async Task<bool> TryStartSlotAsync(DateTimeOffset slotStartUtc, CancellationToken ct)
    {
        if (await state.GetAsync(SlotKey, ct) is { } json && JsonSerializer.Deserialize<DateTimeOffset>(json, StoreJson.Options) >= slotStartUtc)
        {
            return false;
        }

        await state.SetAsync(SlotKey, StoreJson.Write(slotStartUtc), ct);
        return true;
    }
}

/// <summary>
/// Every <see cref="ShellyOptions.IntervalMinutes"/>: reads the latest reading of each property's room sensor
/// from Shelly Cloud and records it. The cloud keeps only the latest reading, so a sensor that reports more
/// often than this is recorded at this interval; one that sleeps longer is recorded once per report.
/// </summary>
public sealed partial class RoomSensorCollector(
    ShellyClient shelly,
    RoomSensorStore store,
    RoomSensorStateService state,
    IPropertyStore properties,
    IOptionsMonitor<ShellyOptions> options,
    TimeProvider time,
    ILogger<RoomSensorCollector> logger)
{
    public const string InternalError = "internal_error";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsRunning => _gate.CurrentCount == 0;

    /// <summary>Runs a collection when a new interval has started since the last one. Called by the scheduler each tick.</summary>
    public async Task RunIfDueAsync(CancellationToken ct)
    {
        var o = options.CurrentValue;
        if (!o.Enabled)
        {
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Clamp(o.IntervalMinutes, 1, 24 * 60)).Ticks;
        var now = time.GetUtcNow().UtcTicks;
        if (await state.TryStartSlotAsync(new DateTimeOffset(now - (now % interval), TimeSpan.Zero), ct))
        {
            await CollectAsync(ct);
        }
    }

    /// <summary>One collection. Returns false when it did not run: disabled, or another run in progress.</summary>
    public async Task<bool> CollectAsync(CancellationToken ct)
    {
        if (!options.CurrentValue.Enabled || !await _gate.WaitAsync(0, ct))
        {
            return false;
        }

        try
        {
            var now = time.GetUtcNow();
            var previous = await state.GetStatusAsync(ct);
            RoomSensorStatus status;
            try
            {
                var sensors = (await properties.ListAsync(ct)).Where(p => p.RoomSensorId is not null).Select(p => (PropertyId: p.Id, DeviceId: p.RoomSensorId!)).ToList();
                var round = await shelly.ReadAsync(sensors, ct);
                foreach (var reading in round.Readings)
                {
                    // Without a time there is no place for it in the history; a made-up one would add a point per collection.
                    if (reading.MeasuredAtUtc is { } at)
                    {
                        await store.UpsertAsync(reading.DeviceId, [new HeatPumpPoint(at.ToUnixTimeSeconds(), reading.TemperatureC, reading.Humidity)], ct);
                    }
                }

                foreach (var (propertyId, deviceId) in sensors)
                {
                    if (round.Errors.TryGetValue(deviceId, out var code))
                    {
                        LogNotRead(logger, propertyId, code);
                    }
                }

                // A sensor whose request failed keeps its last reading; one that Shelly Cloud left out has none.
                var kept = previous.Sensors.Where(s => round.Errors.TryGetValue(s.DeviceId, out var code) && code is not (ShellyException.NoOwnKey or ShellyException.DeviceNotReturned));
                IReadOnlyList<RoomSensorReading> latest = [.. round.Readings, .. kept];
                if (round.Answered || sensors.Count == 0)
                {
                    status = new RoomSensorStatus(now, now, null, 0, latest, round.Errors);
                    LogCollected(logger, round.Readings.Count, sensors.Select(s => s.DeviceId).Distinct(StringComparer.Ordinal).Count());
                }
                else
                {
                    var code = round.Errors.Values.First();
                    status = new RoomSensorStatus(previous.LastSuccessAtUtc, now, code, previous.ConsecutiveFailures + 1, latest, round.Errors);
                    LogFailed(logger, code, status.ConsecutiveFailures);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status = previous with { LastAttemptAtUtc = now, LastError = InternalError, ConsecutiveFailures = previous.ConsecutiveFailures + 1, Errors = null };
                LogUnexpected(logger, status.ConsecutiveFailures, ex);
            }

            await state.SetStatusAsync(status, ct);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Starts a collection that outlives the request that asked for it.</summary>
    public void StartInBackground(CancellationToken stopping) => _ = Task.Run(
        async () =>
        {
            try
            {
                await CollectAsync(stopping);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogBackgroundFailed(logger, ex);
            }
        },
        stopping);

    [LoggerMessage(Level = LogLevel.Information, Message = "Room sensor collection finished: {Readings} of {Sensors} sensor(s) read")]
    private static partial void LogCollected(ILogger logger, int readings, int sensors);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Room sensor of {PropertyId} was not read ({ErrorCode})")]
    private static partial void LogNotRead(ILogger logger, string propertyId, string errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Room sensor collection failed ({ErrorCode}), {Failures} in a row")]
    private static partial void LogFailed(ILogger logger, string errorCode, int failures);

    [LoggerMessage(Level = LogLevel.Error, Message = "Room sensor collection failed unexpectedly, {Failures} in a row")]
    private static partial void LogUnexpected(ILogger logger, int failures, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Manual room sensor collection failed")]
    private static partial void LogBackgroundFailed(ILogger logger, Exception ex);
}

/// <summary>Room sensors (Shelly Cloud), on when <c>Shelly:Enabled</c>. Read-only: a chart per property.</summary>
public static class RoomSensorEndpoints
{
    private const int MaxDays = 366;

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue<bool>("Shelly:Enabled");

    public static void AddRoomSensors(this WebApplicationBuilder builder)
    {
        builder.Services.Configure<ShellyOptions>(builder.Configuration.GetSection("Shelly"));
        builder.Services.AddHttpClient(ShellyClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            // The request URL carries the authorization key.
            .RemoveAllLoggers();
        builder.Services.AddSingleton<ShellyClient>();
        builder.Services.AddSingleton<RoomSensorStore>();
        builder.Services.AddSingleton<RoomSensorStateService>();
        builder.Services.AddSingleton<RoomSensorCollector>();
    }

    public static void MapRoomSensors(this WebApplication app)
    {
        if (!IsEnabled(app.Configuration))
        {
            return;
        }

        var api = app.MapGroup("/api/roomsensors").RequireAuthorization(AuthSetup.Viewer);

        api.MapGet("", async (RoomSensorStateService state, ShellyClient shelly, IPropertyStore properties, IOptionsMonitor<ShellyOptions> options, CancellationToken ct) =>
        {
            var status = await state.GetStatusAsync(ct);
            var sensors = new List<object>();
            foreach (var property in await properties.ListAsync(ct))
            {
                if (property.RoomSensorId is not { } id)
                {
                    continue;
                }

                var reading = status.Sensors.FirstOrDefault(s => s.DeviceId == id);
                sensors.Add(new
                {
                    id,
                    propertyId = property.Id,
                    name = reading?.Name,
                    temperature = reading?.TemperatureC,
                    humidity = reading?.Humidity,
                    battery = reading?.BatteryPercent,
                    measuredAtUtc = reading?.MeasuredAtUtc,
                    error = status.Errors?.GetValueOrDefault(id) ?? status.LastError,
                });
            }

            return Results.Ok(new
            {
                configured = shelly.IsConfigured,
                lastSuccessAtUtc = status.LastSuccessAtUtc,
                lastAttemptAtUtc = status.LastAttemptAtUtc,
                lastError = status.LastError,
                intervalMinutes = options.CurrentValue.IntervalMinutes,
                sensors,
            });
        });

        api.MapGet("/history/{deviceId}", async (string deviceId, int? days, IPropertyStore properties, RoomSensorStore store, TimeProvider time, CancellationToken ct) =>
        {
            if (days is < 1 or > MaxDays)
            {
                return Results.BadRequest(new { error = "invalid_days" });
            }

            // Only a sensor that belongs to a property: the id is the table's partition key.
            if (!(await properties.ListAsync(ct)).Any(p => p.RoomSensorId == deviceId))
            {
                return Results.NotFound();
            }

            var now = time.GetUtcNow();
            return Results.Ok(await store.QueryAsync(deviceId, now.AddDays(-(days ?? 1)), now.AddMinutes(1), ct));
        });

        app.MapPost("/api/admin/roomsensors/collect", (RoomSensorCollector collector, IHostApplicationLifetime lifetime) =>
        {
            if (collector.IsRunning)
            {
                return Results.Conflict(new { error = "collect_running" });
            }

            collector.StartInBackground(lifetime.ApplicationStopping);
            return Results.Accepted();
        }).RequireAuthorization(AuthSetup.Admin);
    }
}
