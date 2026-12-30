using Microsoft.Extensions.Logging;

namespace CashBridge.Ui.Components;

/// <content>Here and not in the Razor file, because the generator of log messages does not see Razor files.</content>
public sealed partial class Ticker
{
    [LoggerMessage(LogLevel.Error, "A periodic update of the screen failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
