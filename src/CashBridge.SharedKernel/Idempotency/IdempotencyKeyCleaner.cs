using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.SharedKernel.Idempotency;

/// <summary>Deletes stored answers after seven days.</summary>
internal sealed partial class IdempotencyKeyCleaner<TContext>(
    IServiceScopeFactory scopes, TimeProvider clock, ILogger<IdempotencyKeyCleaner<TContext>> logger) : BackgroundService
    where TContext : ModuleDbContext
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        var limit = clock.GetUtcNow() - Retention;
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TContext>().Set<IdempotencyKey>()
            .Where(key => key.CreatedAt <= limit)
            .ExecuteDeleteAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DeleteExpiredAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogCleaningFailed(exception);
            }

            await Task.Delay(Interval, clock, stoppingToken);
        }
    }

    [LoggerMessage(LogLevel.Error, "Expired idempotency keys could not be deleted.")]
    private partial void LogCleaningFailed(Exception exception);
}
