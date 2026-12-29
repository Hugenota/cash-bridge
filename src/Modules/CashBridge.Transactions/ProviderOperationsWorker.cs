using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.Transactions;

/// <summary>Keeps performing the operations at providers while the application runs.</summary>
internal sealed partial class ProviderOperationsWorker(
    ProviderOperations operations, TimeProvider clock, ILogger<ProviderOperationsWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                while (await operations.RunDueAsync(stoppingToken) > 0)
                {
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogRoundFailed(exception);
            }

            await Task.Delay(PollInterval, clock, stoppingToken);
        }
    }

    [LoggerMessage(LogLevel.Error, "The operations at providers could not be performed.")]
    private partial void LogRoundFailed(Exception exception);
}
