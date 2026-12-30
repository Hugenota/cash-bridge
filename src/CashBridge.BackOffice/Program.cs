using CashBridge.BackOffice.Cases;
using CashBridge.BackOffice.Components;
using CashBridge.BackOffice.Identity;
using CashBridge.BackOffice.Platform;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

// Every setting is read here, so a missing one stops the start and names itself.
var platform = PlatformOptions.Read(builder.Configuration, builder.Environment.IsDevelopment());

builder.Services.AddSingleton(platform);
builder.Services.AddSignIn(platform, builder.Environment.IsDevelopment());
builder.Services.AddScoped<SessionWatch>();
builder.Services.AddScoped<AdminApi>();
builder.Services.AddScoped<OpenCases>();
AddPlatformClient(AccessTokens.HttpClientName);
AddPlatformClient(AdminApi.HttpClientName);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddCashBridgeUi();
builder.Services.AddHealthChecks();
builder.Services.AddRateLimiter(_ => { });

var app = builder.Build();

// Signing out is a form, and the browser follows it to the API.
app.UseCashBridgeUi(formTarget: platform.PublicAddress);

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseReturnLimit();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
app.MapStaticAssets().AllowAnonymous();
app.MapLogOut();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

void AddPlatformClient(string name) => builder.Services
    .AddHttpClient(name, http =>
    {
        http.BaseAddress = platform.BaseAddress;
        http.Timeout = TimeSpan.FromSeconds(10);
    })
    // A redirect would carry the secret or the token to another address.
    .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false);
