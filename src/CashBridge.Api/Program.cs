using CashBridge.Api;
using CashBridge.Devices;
using CashBridge.Ledger;
using CashBridge.Notifications;
using CashBridge.Participants;
using CashBridge.Providers;
using CashBridge.Reconciliation;
using CashBridge.Sessions;
using CashBridge.Settlement;
using CashBridge.SharedKernel.Http;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.Transactions;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>(
    "database", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    if (context.ProblemDetails.Status == StatusCodes.Status500InternalServerError)
    {
        context.ProblemDetails.Extensions.TryAdd(ErrorHttpExtensions.CodeKey, "internal_error");
    }
});

builder.Services.AddParticipantsModule(builder.Configuration);
builder.Services.AddDevicesModule(builder.Configuration);
builder.Services.AddSessionsModule(builder.Configuration);
builder.Services.AddTransactionsModule(builder.Configuration);
builder.Services.AddProvidersModule(builder.Configuration);
builder.Services.AddLedgerModule(builder.Configuration);
builder.Services.AddSettlementModule(builder.Configuration);
builder.Services.AddReconciliationModule(builder.Configuration);
builder.Services.AddNotificationsModule(builder.Configuration);

var app = builder.Build();

app.UseExceptionHandler();
app.UseIdempotency();

// Liveness only says that the process responds. Checks tagged "ready" decide about readiness.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });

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
