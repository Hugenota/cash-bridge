using CashBridge.Api;
using CashBridge.Devices;
using CashBridge.Ledger;
using CashBridge.Notifications;
using CashBridge.Participants;
using CashBridge.Providers;
using CashBridge.Reconciliation;
using CashBridge.Sessions;
using CashBridge.Settlement;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.Transactions;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = RequestLimits.MaxBodySize);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddRateLimiter(_ => { });
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>(
    "database", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));
builder.Services.AddApiErrors();

builder.Services.AddParticipantsModule(builder.Configuration, builder.Environment);
builder.Services.AddDevicesModule(builder.Configuration);
builder.Services.AddSessionsModule(builder.Configuration);
builder.Services.AddTransactionsModule(builder.Configuration);
builder.Services.AddProvidersModule(builder.Configuration, builder.Environment);
builder.Services.AddLedgerModule(builder.Configuration);
builder.Services.AddSettlementModule(builder.Configuration);
builder.Services.AddReconciliationModule(builder.Configuration);
builder.Services.AddNotificationsModule(builder.Configuration);

var app = builder.Build();

app.UseApiErrors();
// Before the limit, which looks for the secret of the BackOffice in the form.
app.UseReadableForms();
app.UseAnonymousLimit();
app.UseAuthentication();
app.UseRequestLimit();
app.UseAuthorization();
// After authorization, because an idempotency key belongs to the client from the token.
app.UseIdempotency();

// Liveness only says that the process responds. Checks tagged "ready" decide about readiness.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false })
    .AllowAnonymous().DisableRateLimiting();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") })
    .AllowAnonymous();

app.MapParticipantsEndpoints();
app.MapDevicesEndpoints();
app.MapSessionsEndpoints();
app.MapTransactionsEndpoints();
app.MapProvidersEndpoints();
app.MapLedgerEndpoints();
app.MapSettlementEndpoints();
app.MapReconciliationEndpoints();
app.MapNotificationsEndpoints();

app.Run();
