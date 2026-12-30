using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>Keeps dispatching the events of one module while the application runs.</summary>
internal sealed partial class OutboxWorker<TContext>(
    OutboxDispatcher<TContext> dispatcher, TimeProvider clock, ILogger<OutboxWorker<TContext>> logger) : BackgroundService
    where TContext : ModuleDbContext
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await dispatcher.DispatchBatchAsync(stoppingToken) > 0)
                {
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // For example a lost database connection. The next round tries again.
                LogDispatchFailed(exception);
            }

            await Task.Delay(PollInterval, clock, stoppingToken);
        }
    }

    [LoggerMessage(LogLevel.Error, "The outbox could not be dispatched.")]
    private partial void LogDispatchFailed(Exception exception);
}
