using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;

namespace CashBridge.Providers;

internal enum ProviderOperationType
{
    Capture,
    Release,
    Credit,
}

/// <summary>One order for a provider. The reference names the hold or, for a credit, the destination.</summary>
internal sealed record ProviderOperation(Guid Id, ProviderOperationType Type, string Reference, Money? Amount);

/// <summary>What an adapter learned from one request.</summary>
internal abstract record ProviderAnswer
{
    /// <summary>The provider recorded this operation with this result. It may be another operation than the one asked about.</summary>
    public sealed record Recorded(ProviderOperation Operation, ProviderOperationResult Result) : ProviderAnswer;

    public sealed record NoRecord : ProviderAnswer;

    public sealed record Unclear : ProviderAnswer;
}

/// <summary>
/// The protocol of one provider. An adapter only translates: it sends each request once and reports exactly what
/// the provider recorded. <see cref="RecoveringProviderGateway"/> decides what that means.
/// </summary>
internal interface IProviderAdapter
{
    ProviderCapabilities Capabilities { get; }

    Task<ProviderAnswer> SendAsync(ProviderOperation operation, CancellationToken cancellationToken);

    Task<ProviderAnswer> FindAsync(Guid operationId, CancellationToken cancellationToken);
}
