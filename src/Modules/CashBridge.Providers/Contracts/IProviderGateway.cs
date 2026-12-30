using CashBridge.SharedKernel;

namespace CashBridge.Providers.Contracts;

/// <summary>
/// Moves funds at one provider. Repeating a call with the same <c>operationId</c> never moves them twice,
/// so after <see cref="ProviderOperationResult.Unknown"/>, an exception or a restart the caller repeats the same call.
/// Create the identifier and save it before the first call.
/// </summary>
public interface IProviderGateway
{
    ProviderCapabilities Capabilities { get; }

    /// <summary>Takes the amount from the hold. The provider releases the rest of the hold.</summary>
    Task<ProviderOperationResult> CaptureAsync(
        Guid operationId, string holdReference, Money amount, CancellationToken cancellationToken);

    /// <summary>Releases the whole hold. A hold that no longer exists counts as released.</summary>
    Task<ProviderOperationResult> ReleaseAsync(
        Guid operationId, string holdReference, CancellationToken cancellationToken);

    /// <summary>Adds the amount to the customer's account.</summary>
    Task<ProviderOperationResult> CreditAsync(
        Guid operationId, string destinationReference, Money amount, CancellationToken cancellationToken);

    /// <summary>
    /// Asks what happened to an operation. Null means that the provider has no record of it. For information only: the
    /// answer is not compared with any order, so it may describe a different one. To decide about funds, repeat the
    /// capture, release or credit with the same identifier.
    /// </summary>
    Task<ProviderOperationResult?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken);
}
