using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Logging;
using Polly;

namespace CashBridge.Providers.DemoBank;

/// <summary>
/// Translates orders to the protocol of the demo bank: <c>PUT</c> and <c>GET /v1/operations/{operationId}</c>.
/// Only a complete answer counts. Anything else is unclear.
/// </summary>
internal sealed partial class DemoBankAdapter(HttpClient http, ILogger<DemoBankAdapter> logger) : IProviderAdapter
{
    public ProviderCapabilities Capabilities { get; } = new(CanCredit: true);

    public Task<ProviderAnswer> SendAsync(ProviderOperation operation, CancellationToken cancellationToken) =>
        ExchangeAsync(HttpMethod.Put, operation.Id, OperationRequest.From(operation), cancellationToken);

    public Task<ProviderAnswer> FindAsync(Guid operationId, CancellationToken cancellationToken) =>
        ExchangeAsync(HttpMethod.Get, operationId, null, cancellationToken);

    private async Task<ProviderAnswer> ExchangeAsync(
        HttpMethod method, Guid operationId, OperationRequest? body, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, $"v1/operations/{operationId}");
            request.Content = body is null ? null : JsonContent.Create(body);
            using var response = await http.SendAsync(request, cancellationToken);

            if (method == HttpMethod.Get && response.StatusCode == HttpStatusCode.NotFound)
            {
                return new ProviderAnswer.NoRecord();
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                var answer = JsonSerializer.Deserialize<OperationResponse>(content, JsonSerializerOptions.Web);
                if (answer?.OperationId == operationId
                    && answer.ToOperation() is { } operation
                    && answer.ToResult(operation) is { } result)
                {
                    return new ProviderAnswer.Recorded(operation, result);
                }
            }

            LogUnclearAnswer(method, operationId, (int)response.StatusCode);
        }
        catch (Exception exception) when (IsMissingAnswer(exception, cancellationToken))
        {
            LogMissingAnswer(exception, method, operationId);
        }

        return new ProviderAnswer.Unclear();
    }

    // Cancellation by the caller is not an answer about the operation, so it stays an exception.
    private static bool IsMissingAnswer(Exception exception, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && exception is HttpRequestException or ExecutionRejectedException or OperationCanceledException or JsonException;

    [GeneratedRegex(@"\A[a-z][a-z_]{0,63}\z")]
    private static partial Regex RejectionCode { get; }

    [LoggerMessage(LogLevel.Warning, "Unclear answer to {Method} for provider operation {OperationId}: status {StatusCode}")]
    private partial void LogUnclearAnswer(HttpMethod method, Guid operationId, int statusCode);

    [LoggerMessage(LogLevel.Warning, "No readable answer to {Method} for provider operation {OperationId}")]
    private partial void LogMissingAnswer(Exception exception, HttpMethod method, Guid operationId);

    private sealed record OperationRequest(string Type, string? HoldId, string? AccountId, AmountDto? Amount)
    {
        public static OperationRequest From(ProviderOperation operation) => operation.Type switch
        {
            ProviderOperationType.Capture => new("capture", operation.Reference, null, AmountDto.From(operation.Amount)),
            ProviderOperationType.Release => new("release", operation.Reference, null, null),
            ProviderOperationType.Credit => new("credit", null, operation.Reference, AmountDto.From(operation.Amount)),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    /// <summary>The bank repeats the whole order next to its result.</summary>
    private sealed record OperationResponse(
        Guid OperationId, string? Type, string? HoldId, string? AccountId, AmountDto? Amount, string? Status, string? Code)
    {
        /// <summary>Returns null when a part of the order is missing.</summary>
        public ProviderOperation? ToOperation() => (Type, HoldId, AccountId, Amount?.ToMoney()) switch
        {
            ("capture", { } hold, null, { } amount) => new(OperationId, ProviderOperationType.Capture, hold, amount),
            ("release", { } hold, null, null) when Amount is null => new(OperationId, ProviderOperationType.Release, hold, null),
            ("credit", null, { } account, { } amount) => new(OperationId, ProviderOperationType.Credit, account, amount),
            _ => null,
        };

        /// <summary>Returns null when there is no final result.</summary>
        public ProviderOperationResult? ToResult(ProviderOperation operation) => Status switch
        {
            "completed" when Code is null => new ProviderOperationResult.Confirmed(operation.Amount),
            // Without the hold the funds are already free, which is all that a release is for.
            "rejected" when operation.Type == ProviderOperationType.Release
                && Code is "hold_released" or "hold_expired" or "hold_not_found" => new ProviderOperationResult.Confirmed(null),
            "rejected" when Code is not null && RejectionCode.IsMatch(Code) => new ProviderOperationResult.Rejected(Code),
            _ => null,
        };
    }

    private sealed record AmountDto(long MinorUnits, string? Currency)
    {
        public static AmountDto? From(Money? amount) => amount is { } money ? new(money.MinorUnits, money.Currency.Code) : null;

        public Money? ToMoney() =>
            CashBridge.SharedKernel.Currency.FromCode(Currency) is { IsSuccess: true, Value: var currency }
                ? new Money(MinorUnits, currency)
                : null;
    }
}
