using CashBridge.Simulators.Provider.Bank;
using CashBridge.Simulators.Provider.Customers;
using CashBridge.Simulators.Provider.Platform;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Every setting is read here, so a missing one stops the start and names itself.
var connectionString = builder.Configuration.GetRequired("ConnectionStrings:Bank");
var apiKey = builder.Configuration.GetRequired("Bank:ApiKey");
var platform = PlatformOptions.Read(builder.Configuration, builder.Environment.IsDevelopment());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDbContextFactory<BankDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddHealthChecks().AddCheck<BankDatabaseCheck>(
    "database", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));

builder.Services.AddSingleton(platform);
builder.Services.AddSingleton<AccessTokenSource>();
builder.Services.AddTransient<AccessTokenHandler>();
builder.Services.AddSingleton<PartnerApiClient>();
AddPlatformClient(AccessTokenSource.HttpClientName);
AddPlatformClient(PartnerApiClient.HttpClientName).AddHttpMessageHandler<AccessTokenHandler>();

builder.Services.AddSingleton<OperationProcessor>();
builder.Services.AddSingleton<PaymentService>();
builder.Services.AddHostedService<BankStartup>();
builder.Services.AddHostedService<PendingConsentWorker>();

var app = builder.Build();

app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
app.MapOperations(apiKey);

app.Run();

IHttpClientBuilder AddPlatformClient(string name) => builder.Services
    .AddHttpClient(name, http =>
    {
        http.BaseAddress = platform.BaseAddress;
        http.Timeout = TimeSpan.FromSeconds(10);
    })
    // A redirect would carry the secret, the QR token and the customer's reference to another address.
    .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false);
