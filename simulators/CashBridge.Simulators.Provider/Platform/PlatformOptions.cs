namespace CashBridge.Simulators.Provider.Platform;

/// <summary>
/// How the bank reaches CashBridge, read from the section <c>CashBridge</c>. The QR prefix is everything
/// that precedes the token in a QR code.
/// </summary>
internal sealed record PlatformOptions(Uri BaseAddress, string QrPrefix, string ClientId, string ClientSecret)
{
    public static PlatformOptions Read(IConfiguration configuration) => new(
        new Uri(configuration.GetRequired("CashBridge:BaseAddress"), UriKind.Absolute),
        configuration.GetRequired("CashBridge:QrPrefix"),
        configuration.GetRequired("CashBridge:ClientId"),
        configuration.GetRequired("CashBridge:ClientSecret"));
}

internal static class ConfigurationExtensions
{
    public static string GetRequired(this IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"The setting '{key}' is missing.");
}
