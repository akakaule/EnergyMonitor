var builder = DistributedApplication.CreateBuilder(args);

// Local development: Azurite for Table Storage, and a fake Eloverblik + Telegram + Sensibo + Shelly + weather so the whole flow can be
// driven without real credentials. Set UseRealUpstreams=true (and the secrets with `dotnet user-secrets`
// on EnergyMonitor.Web) to talk to the real services instead.
var tables = builder.AddAzureStorage("storage")
    .RunAsEmulator(emulator => emulator.WithLifetime(ContainerLifetime.Persistent))
    .AddTables("tables");

var web = builder.AddDotnetProject("energymonitor", "../EnergyMonitor.Web/EnergyMonitor.Web.csproj")
    .WithReference(tables)
    .WaitFor(tables)
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

if (!string.Equals(builder.Configuration["UseRealUpstreams"], "true", StringComparison.OrdinalIgnoreCase))
{
    var fake = builder.AddDotnetProject("fake-upstreams", "../../tests/EnergyMonitor.FakeUpstreams/EnergyMonitor.FakeUpstreams.csproj");
    var fakeUrl = fake.GetEndpoint("http");
    web.WaitFor(fake)
        .WithEnvironment("Eloverblik__BaseUrl", ReferenceExpression.Create($"{fakeUrl}/customerapi/api/"))
        .WithEnvironment("Eloverblik__RefreshToken", "fake-refresh-token")
        .WithEnvironment("Eloverblik__RetryBaseDelaySeconds", "2")
        .WithEnvironment("Telegram__BaseUrl", fakeUrl)
        .WithEnvironment("Telegram__BotToken", "000000:fake-bot-token")
        .WithEnvironment("Telegram__ChatIds__0", "1000")
        .WithEnvironment("Weather__BaseUrl", ReferenceExpression.Create($"{fakeUrl}/"))
        .WithEnvironment("Sensibo__Enabled", "true")
        .WithEnvironment("Sensibo__BaseUrl", ReferenceExpression.Create($"{fakeUrl}/sensibo/api/v2/"))
        .WithEnvironment("Sensibo__ApiKey", "sensibo-KEY-do-not-log")
        .WithEnvironment("Shelly__Enabled", "true")
        .WithEnvironment("Shelly__ServerUri", ReferenceExpression.Create($"{fakeUrl}/shelly"))
        .WithEnvironment("Shelly__AuthKey", "shelly-AUTH-KEY-do-not-log")
        .WithEnvironment("Shelly__Properties__hjem__AuthKey", "shelly-SECOND-KEY-do-not-log");
}

builder.Build().Run();
