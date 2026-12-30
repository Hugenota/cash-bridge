using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.Reconciliation;

/// <summary>Registers the module in the host. This is the only public type outside <c>Contracts</c>.</summary>
public static class ReconciliationModule
{
    public static IServiceCollection AddReconciliationModule(this IServiceCollection services, IConfiguration configuration) => services
        .AddModuleDatabase<ReconciliationDbContext>(ReconciliationDbContext.Schema)
        .AddIdempotency<ReconciliationDbContext>()
        .AddIntegrationEventHandler<ReconciliationDbContext, WithdrawalDisputed, CaseKeeper>()
        .AddIntegrationEventHandler<ReconciliationDbContext, DisputeSettled, CaseKeeper>()
        .AddIntegrationEventHandler<ReconciliationDbContext, JournalBroken, CaseKeeper>()
        .AddIntegrationEventHandler<ReconciliationDbContext, DecisionApproved, DecisionCarrier>();

    public static IEndpointRouteBuilder MapReconciliationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        AdminEndpoints.Map(endpoints);

        return endpoints;
    }
}
