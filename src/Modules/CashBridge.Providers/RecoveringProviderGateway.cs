using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Logging;

namespace CashBridge.Providers;

/// <summary>
/// Rules shared by all providers. An unclear operation is sent again only after the provider said that it has no record of it.
/// There is one such attempt and no delay: longer retries belong to the caller, whose schedule survives a restart.
/// </summary>
internal sealed partial class RecoveringProviderGateway(IProviderGateway adapter, ILogger<RecoveringProviderGateway> logger)
    : IProviderGateway
{
    public ProviderCapabilities Capabilities => adapter.Capabilities;

    public Task<ProviderOperationResult> CaptureAsync(
        Guid operationId, string holdReference, Money amount, CancellationToken cancellationToken)
    {
        RequirePositive(amount);

        return SendAsync(
            operationId, holdReference, amount, () => adapter.CaptureAsync(operationId, holdReference, amount, cancellationToken), cancellationToken);
    }

    public Task<ProviderOperationResult> ReleaseAsync(
        Guid operationId, string holdReference, CancellationToken cancellationToken) =>
        SendAsync(
            operationId, holdReference, null, () => adapter.ReleaseAsync(operationId, holdReference, cancellationToken), cancellationToken);

    public async Task<ProviderOperationResult> CreditAsync(
        Guid operationId, string destinationReference, Money amount, CancellationToken cancellationToken)
    {
        RequirePositive(amount);
        if (!Capabilities.CanCredit)
        {
            return new ProviderOperationResult.Rejected("operation_not_supported");
        }

        return await SendAsync(
            operationId, destinationReference, amount, () => adapter.CreditAsync(operationId, destinationReference, amount, cancellationToken), cancellationToken);
    }

    public Task<ProviderOperationResult?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
        adapter.GetOperationAsync(operationId, cancellationToken);

    private async Task<ProviderOperationResult> SendAsync(
        Guid operationId,
        string reference,
        Money? amount,
        Func<Task<ProviderOperationResult>> send,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(operationId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);

        var result = await send();
        if (result is ProviderOperationResult.Unknown)
        {
            result = await adapter.GetOperationAsync(operationId, cancellationToken) ?? await send();
        }

        // The query knows only the identifier, so it could confirm a different operation saved under the same one.
        if (result is ProviderOperationResult.Confirmed confirmed && confirmed.Amount != amount)
        {
            LogAmountMismatch(operationId, amount, confirmed.Amount);

            return ProviderOperationResult.Unknown.Instance;
        }

        return result;
    }

    private static void RequirePositive(Money amount) =>
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount.MinorUnits, nameof(amount));

    [LoggerMessage(LogLevel.Error, "Provider confirmed operation {OperationId} with amount {Confirmed} instead of {Requested}")]
    private partial void LogAmountMismatch(Guid operationId, Money? requested, Money? confirmed);
}
