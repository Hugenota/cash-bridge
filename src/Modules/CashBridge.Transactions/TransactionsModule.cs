using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Transactions;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class TransactionsModule
{
    public static IServiceCollection AddTransactionsModule(this IServiceCollection services, IConfiguration configuration) =>
        services
            .AddModuleDatabase<TransactionsDbContext>(TransactionsDbContext.Schema)
            .AddIdempotency<TransactionsDbContext>();

    public static IEndpointRouteBuilder MapTransactionsEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
