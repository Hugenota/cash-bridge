using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.SharedKernel.Idempotency;

public static class IdempotencyExtensions
{
    /// <summary>
    /// Requires an <c>Idempotency-Key</c> header. The endpoint runs inside a transaction of
    /// <typeparamref name="TContext"/>, so it must save its changes and must not start its own transaction.
    /// It may call one other module at a time, which uses a second database connection.
    /// </summary>
    public static RouteHandlerBuilder RequireIdempotency<TContext>(this RouteHandlerBuilder endpoint)
        where TContext : ModuleDbContext =>
        endpoint.WithMetadata(new IdempotencyMetadata(typeof(TContext)));

    /// <summary>Adds the table of stored answers. Call it from <c>OnModelCreating</c>.</summary>
    public static void AddIdempotencyKeys(this ModelBuilder modelBuilder) =>
        modelBuilder.Entity<IdempotencyKey>(key =>
        {
            key.ToTable("idempotency_keys");
            key.HasKey(k => new { k.ClientId, k.KeyHash });
            key.HasIndex(k => k.CreatedAt);
        });

    public static IServiceCollection AddIdempotency<TContext>(this IServiceCollection services)
        where TContext : ModuleDbContext
    {
        services.AddSingleton<IdempotencyKeyCleaner<TContext>>();
        services.AddHostedService(provider => provider.GetRequiredService<IdempotencyKeyCleaner<TContext>>());

        return services;
    }

    /// <summary>Must come after authentication and authorization, because a key belongs to the authenticated client.</summary>
    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder app) => app.UseMiddleware<IdempotencyMiddleware>();
}
