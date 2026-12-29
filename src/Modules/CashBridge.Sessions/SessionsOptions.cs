namespace CashBridge.Sessions;

internal sealed class SessionsOptions
{
    public const string Section = "Sessions";

    private const string RequiredEnding = "/s#";

    /// <summary>
    /// The beginning of every QR code. The token follows "#", the part of an address that a browser never sends,
    /// so scanning the code with an ordinary camera does not put the token in the logs of a server.
    /// </summary>
    public string QrPrefix { get; set; } = "";

    public bool IsValid(bool isDevelopment) =>
        Uri.TryCreate(QrPrefix, UriKind.Absolute, out var address)
        && QrPrefix == $"{address.Scheme}://{address.Authority}{RequiredEnding}"
        && (address.Scheme == Uri.UriSchemeHttps || (isDevelopment && address.Scheme == Uri.UriSchemeHttp));
}
