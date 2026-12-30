using CashBridge.SharedKernel.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CashBridge.SharedKernel.Persistence;

public static class ModuleDatabaseExtensions
{
    /// <summary>All modules share one database.</summary>
    public const string ConnectionStringName = "CashBridge";

    /// <summary>Registers the context of a module, its migrations at startup, and the delivery of its events.</summary>
    public static IServiceCollection AddModuleDatabase<TContext>(this IServiceCollection services, string schema)
        where TContext : ModuleDbContext
    {
        services.TryAddSingleton<OutboxInterceptor>();
        services.AddDbContext<TContext>((provider, options) => options
            .UseNpgsql(
                provider.GetRequiredService<IConfiguration>().GetConnectionString(ConnectionStringName)
                    ?? throw new InvalidOperationException($"The connection string \"{ConnectionStringName}\" is not configured."),
                npgsql => npgsql.MigrationsHistoryTable(HistoryRepository.DefaultTableName, schema))
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(provider.GetRequiredService<OutboxInterceptor>()));

        services.AddSingleton<OutboxDispatcher<TContext>>();
        services.AddHostedService<ModuleMigrator<TContext>>();
        services.AddHostedService<OutboxWorker<TContext>>();

        return services;
    }

    /// <summary>
    /// Subscribes a handler to an event of any module. The handler works on <typeparamref name="TContext"/>, the context
    /// of its own module.
    /// </summary>
    public static IServiceCollection AddIntegrationEventHandler<TContext, TEvent, THandler>(this IServiceCollection services)
        where TContext : ModuleDbContext
        where TEvent : class, IIntegrationEvent
        where THandler : class, IIntegrationEventHandler<TEvent>
    {
        services.AddScoped<THandler>();
        services.AddSingleton<IntegrationEventSubscription, IntegrationEventSubscription<TContext, TEvent, THandler>>();

        return services;
    }
}
