namespace CashBridge.Simulators.Provider.Customers;

internal sealed partial class PendingConsentWorker(
    PaymentService payments, TimeProvider clock, ILogger<PendingConsentWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await payments.SettlePendingAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailure(exception);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "Pending consents were not sent, the next attempt follows")]
    private partial void LogFailure(Exception exception);
}
