using System.Runtime.CompilerServices;

namespace CashBridge.IntegrationTests.Infrastructure;

internal static class TestHostSettings
{
    /// <summary>
    /// Every host watches its settings files for changes, and Linux allows a user 128 watchers by default. The tests start
    /// more hosts than that and never change a file, so they do not watch.
    /// </summary>
    [ModuleInitializer]
    internal static void DoNotWatchFiles() => Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
}
