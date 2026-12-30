using CashBridge.Simulators.Device;
using CashBridge.Simulators.Device.Cash;
using CashBridge.Simulators.Device.Components;
using CashBridge.Simulators.Device.Engine;
using CashBridge.Simulators.Device.Failures;
using CashBridge.Simulators.Device.Journal;
using CashBridge.Simulators.Device.Platform;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

var options = DeviceOptions.Read(builder.Configuration, builder.Environment.IsDevelopment());
var directory = Directory.CreateDirectory(options.DataDirectory).FullName;

builder.Services.AddHealthChecks();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(options);

builder.Services.AddSingleton(_ => new IdentityStore(directory));
builder.Services.AddSingleton(services => new DeviceJournal(
    Path.Combine(directory, "journal.db"), services.GetRequiredService<TimeProvider>(), services.GetRequiredService<IdentityStore>().Current));
builder.Services.AddSingleton<DeviceFailures>();
builder.Services.AddTransient<FailureHandler>();
builder.Services.AddSingleton<ICashDispenser>(services =>
    new SimulatedDispenser(directory, options.Cassettes, options.TimePerNote,
        services.GetRequiredService<DeviceFailures>(), services.GetRequiredService<TimeProvider>()));

builder.Services.AddSingleton<ServerClock>();
builder.Services.AddTransient<ServerClockHandler>();
builder.Services.AddSingleton<DeviceTokens>();
builder.Services.AddTransient<DeviceTokenHandler>();
builder.Services.AddSingleton<PlatformClient>();
AddPlatformClient(DeviceTokens.HttpClientName).AddHttpMessageHandler<FailureHandler>().AddHttpMessageHandler<ServerClockHandler>();
AddPlatformClient(PlatformClient.HttpClientName).AddHttpMessageHandler<FailureHandler>()
    .AddHttpMessageHandler<DeviceTokenHandler>().AddHttpMessageHandler<ServerClockHandler>();

builder.Services.AddSingleton<AtmEngine>();
builder.Services.AddHostedService<AtmWorker>();
builder.Services.AddHostedService<CommandListener>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddCashBridgeUi();

var app = builder.Build();

app.UseCashBridgeUi();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use((context, next) =>
{
    // Scripts read these answers, so they must not turn into pages.
    if ((context.Request.Path.StartsWithSegments("/service") || context.Request.Path.StartsWithSegments(FailureEndpoints.Path))
        && context.Features.Get<IStatusCodePagesFeature>() is { } pages)
    {
        pages.Enabled = false;
    }

    return next(context);
});
app.UseAntiforgery();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
if (app.Environment.IsDevelopment())
{
    app.MapService();
}

if (app.Configuration.GetValue<bool>(FailureEndpoints.Setting))
{
    app.MapFailures();
}

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Opened before the first request, so a second process with the same journal stops here.
app.Services.GetRequiredService<DeviceJournal>();
app.Run();

IHttpClientBuilder AddPlatformClient(string name) => builder.Services
    .AddHttpClient(name, http =>
    {
        http.BaseAddress = options.CashBridge;
        http.Timeout = TimeSpan.FromSeconds(5);
    })
    // A redirect would carry the token to another address.
    .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false);
