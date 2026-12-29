namespace CashBridge.SharedKernel.Idempotency;

/// <summary>The stored answer to a request, so a repeated request gets the same answer without a second effect.</summary>
internal sealed class IdempotencyKey
{
    public required string ClientId { get; init; }

    /// <summary>Hash of the key. The key itself decrypts <see cref="ResponseBody"/>, so it is never stored.</summary>
    public required byte[] KeyHash { get; init; }

    public required byte[] RequestHash { get; init; }

    public required int StatusCode { get; init; }

    public required string? ContentType { get; init; }

    /// <summary>Encrypted, because an answer may contain a secret, such as the QR token of a new session.</summary>
    public required byte[] ResponseBody { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }
}
