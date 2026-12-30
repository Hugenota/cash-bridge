using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.Transactions;

/// <summary>Keeps looking for withdrawals whose time is up while the application runs.</summary>
internal sealed partial class WithdrawalDeadlinesWorker(
    WithdrawalDeadlines deadlines, TimeProvider clock, ILogger<WithdrawalDeadlinesWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await deadlines.RunDueAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogRoundFailed(exception);
            }

            await Task.Delay(PollInterval, clock, stoppingToken);
        }
    }

    [LoggerMessage(LogLevel.Error, "The deadlines of withdrawals could not be checked.")]
    private partial void LogRoundFailed(Exception exception);
}
