namespace CashBridge.Participants.Identity;

/// <summary>A proof that has already given a token. The same one is refused the second time.</summary>
internal sealed class UsedClientAssertion
{
    public const int MaxJtiLength = 100;

    public required string ClientId { get; init; }

    public required string Jti { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}
