namespace CashBridge.BackOffice.Platform;

/// <summary>
/// How the BackOffice reaches the API, read from the section <c>CashBridge</c>. In containers the server and the browser
/// see the API at two different addresses.
/// </summary>
/// <param name="BaseAddress">For the requests of this server.</param>
/// <param name="PublicAddress">For the browser, where it signs in. The same as <c>Identity:Issuer</c> of the API.</param>
/// <param name="ClientSecret">The secret of this application in the API.</param>
internal sealed record PlatformOptions(Uri BaseAddress, Uri PublicAddress, string ClientSecret)
{
    public const string ClientId = "backoffice";

    /// <param name="configuration">The settings of the application.</param>
    /// <param name="allowHttp">True only in Development, because every request carries a secret or a token.</param>
    public static PlatformOptions Read(IConfiguration configuration, bool allowHttp) => new(
        ReadAddress(configuration, "CashBridge:BaseAddress", allowHttp),
        ReadAddress(configuration, "CashBridge:PublicAddress", allowHttp),
        ReadRequired(configuration, "CashBridge:ClientSecret"));

    private static Uri ReadAddress(IConfiguration configuration, string key, bool allowHttp) =>
        Uri.TryCreate(ReadRequired(configuration, key), UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps || (allowHttp && address.Scheme == Uri.UriSchemeHttp))
            ? address
            : throw new InvalidOperationException(
                $"The setting '{key}' must be an absolute https address (http only in Development).");

    private static string ReadRequired(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"The setting '{key}' is missing.");
}
