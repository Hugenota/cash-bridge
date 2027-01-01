using CashBridge.Devices.Contracts;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Transactions;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class TransactionsModule
{
    public static IServiceCollection AddTransactionsModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<WithdrawalTimes>()
            .Bind(configuration.GetSection(WithdrawalTimes.Section))
            .Validate(times => times.IsValid(), $"Every time in {WithdrawalTimes.Section} must be from one second to one day.")
            .ValidateOnStart();

        return services
            .AddScoped<DeviceSessions>()
            .AddScoped<IWithdrawalDisputes, WithdrawalDisputes>()
            .AddSingleton<ProviderOperations>()
            .AddHostedService<ProviderOperationsWorker>()
            .AddSingleton<WithdrawalDeadlines>()
            .AddHostedService<WithdrawalDeadlinesWorker>()
            .AddModuleDatabase<TransactionsDbContext>(TransactionsDbContext.Schema)
            .AddIdempotency<TransactionsDbContext>()
            .AddIntegrationEventHandler<TransactionsDbContext, SessionClaimed, ClaimedSessions>()
            .AddIntegrationEventHandler<TransactionsDbContext, WithdrawalAuthorized, DispenseOrders>()
            .AddIntegrationEventHandler<TransactionsDbContext, DispenseClaimed, DispenseProgress>()
            .AddIntegrationEventHandler<TransactionsDbContext, DispenseWithdrawn, DispenseProgress>()
            .AddIntegrationEventHandler<TransactionsDbContext, DispenseReported, DispenseProgress>()
            .AddIntegrationEventHandler<TransactionsDbContext, DispenseContradicted, DispenseProgress>();
    }

    public static IEndpointRouteBuilder MapTransactionsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        DeviceEndpoints.Map(endpoints);
        PartnerEndpoints.Map(endpoints);
        AdminEndpoints.Map(endpoints);

        return endpoints;
    }
}
