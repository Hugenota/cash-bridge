namespace CashBridge.Simulators.Device.Engine;

/// <summary>Keeps the engine going, whether or not anybody looks at the screen.</summary>
internal sealed partial class AtmWorker(AtmEngine engine, TimeProvider clock, ILogger<AtmWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await engine.RunAsync(stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                LogFailure(exception);
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "A step of the device failed. The next attempt is in five seconds")]
    private partial void LogFailure(Exception exception);
}
