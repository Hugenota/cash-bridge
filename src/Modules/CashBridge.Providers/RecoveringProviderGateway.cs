using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Logging;

namespace CashBridge.Providers;

/// <summary>
/// Rules shared by all providers. An unclear operation is sent again only after the provider said that it has no record of it.
/// There is one such attempt and no delay: longer retries belong to the caller, whose schedule survives a restart.
/// </summary>
internal sealed partial class RecoveringProviderGateway(IProviderAdapter adapter, ILogger<RecoveringProviderGateway> logger)
    : IProviderGateway
{
    public ProviderCapabilities Capabilities => adapter.Capabilities;

    public Task<ProviderOperationResult> CaptureAsync(
        Guid operationId, string holdReference, Money amount, CancellationToken cancellationToken) =>
        SendAsync(new ProviderOperation(operationId, ProviderOperationType.Capture, holdReference, amount), cancellationToken);

    public Task<ProviderOperationResult> ReleaseAsync(
        Guid operationId, string holdReference, CancellationToken cancellationToken) =>
        SendAsync(new ProviderOperation(operationId, ProviderOperationType.Release, holdReference, null), cancellationToken);

    public async Task<ProviderOperationResult> CreditAsync(
        Guid operationId, string destinationReference, Money amount, CancellationToken cancellationToken) =>
        Capabilities.CanCredit
            ? await SendAsync(new ProviderOperation(operationId, ProviderOperationType.Credit, destinationReference, amount), cancellationToken)
            : new ProviderOperationResult.Rejected("operation_not_supported");

    public async Task<ProviderOperationResult?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
        await adapter.FindAsync(operationId, cancellationToken) switch
        {
            ProviderAnswer.Recorded recorded => recorded.Result,
            ProviderAnswer.NoRecord => null,
            _ => ProviderOperationResult.Unknown.Instance,
        };

    private async Task<ProviderOperationResult> SendAsync(ProviderOperation operation, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(operation.Id, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation.Reference);
        if (operation.Amount is { } amount)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount.MinorUnits);
        }

        var answer = await adapter.SendAsync(operation, cancellationToken);
        if (answer is not ProviderAnswer.Recorded)
        {
            answer = await adapter.FindAsync(operation.Id, cancellationToken);
            if (answer is ProviderAnswer.NoRecord)
            {
                answer = await adapter.SendAsync(operation, cancellationToken);
            }
        }

        if (answer is not ProviderAnswer.Recorded recorded)
        {
            return ProviderOperationResult.Unknown.Instance;
        }

        // A result recorded for another order says nothing about this one, whether it is a confirmation or a refusal.
        if (recorded.Operation != operation)
        {
            LogMismatch(operation.Id);

            return ProviderOperationResult.Unknown.Instance;
        }

        return recorded.Result;
    }

    [LoggerMessage(LogLevel.Error, "Provider recorded another order under operation {OperationId}")]
    private partial void LogMismatch(Guid operationId);
}
