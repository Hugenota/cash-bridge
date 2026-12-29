namespace CashBridge.Simulators.Provider.Platform;

/// <summary>
/// How the bank reaches CashBridge, read from the section <c>CashBridge</c>. The QR prefix is everything
/// that precedes the token in a QR code.
/// </summary>
internal sealed record PlatformOptions(Uri BaseAddress, string QrPrefix, string ClientId, string ClientSecret)
{
    /// <param name="configuration">The settings of the application.</param>
    /// <param name="allowHttp">True only in Development, because every request carries a secret.</param>
    public static PlatformOptions Read(IConfiguration configuration, bool allowHttp) => new(
        ReadAddress(configuration, "CashBridge:BaseAddress", allowHttp),
        configuration.GetRequired("CashBridge:QrPrefix"),
        configuration.GetRequired("CashBridge:ClientId"),
        configuration.GetRequired("CashBridge:ClientSecret"));

    private static Uri ReadAddress(IConfiguration configuration, string key, bool allowHttp) =>
        Uri.TryCreate(configuration.GetRequired(key), UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps || (allowHttp && address.Scheme == Uri.UriSchemeHttp))
            ? address
            : throw new InvalidOperationException(
                $"The setting '{key}' must be an absolute https address (http only in Development).");
}

internal static class ConfigurationExtensions
{
    public static string GetRequired(this IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"The setting '{key}' is missing.");
}
