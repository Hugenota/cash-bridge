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
/// Translates the port to the protocol of the demo bank: <c>PUT</c> and <c>GET /v1/operations/{operationId}</c>.
/// Only a complete and consistent answer decides about funds. Anything else is unknown.
/// </summary>
internal sealed partial class DemoBankAdapter(HttpClient http, ILogger<DemoBankAdapter> logger) : IProviderGateway
{
    private const string Capture = "capture";
    private const string Release = "release";
    private const string Credit = "credit";

    public ProviderCapabilities Capabilities { get; } = new(CanCredit: true);

    public Task<ProviderOperationResult> CaptureAsync(
        Guid operationId, string holdReference, Money amount, CancellationToken cancellationToken) =>
        PutAsync(operationId, new OperationRequest(Capture, holdReference, null, AmountDto.From(amount)), cancellationToken);

    public Task<ProviderOperationResult> ReleaseAsync(
        Guid operationId, string holdReference, CancellationToken cancellationToken) =>
        PutAsync(operationId, new OperationRequest(Release, holdReference, null, null), cancellationToken);

    public Task<ProviderOperationResult> CreditAsync(
        Guid operationId, string destinationReference, Money amount, CancellationToken cancellationToken) =>
        PutAsync(operationId, new OperationRequest(Credit, null, destinationReference, AmountDto.From(amount)), cancellationToken);

    public Task<ProviderOperationResult?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, operationId, null, cancellationToken);

    private async Task<ProviderOperationResult> PutAsync(
        Guid operationId, OperationRequest operation, CancellationToken cancellationToken) =>
        await SendAsync(HttpMethod.Put, operationId, operation, cancellationToken) ?? ProviderOperationResult.Unknown.Instance;

    private async Task<ProviderOperationResult?> SendAsync(
        HttpMethod method, Guid operationId, OperationRequest? operation, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, $"v1/operations/{operationId}");
            request.Content = operation is null ? null : JsonContent.Create(operation);
            using var response = await http.SendAsync(request, cancellationToken);

            if (method == HttpMethod.Get && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                var answer = JsonSerializer.Deserialize<OperationResponse>(body, JsonSerializerOptions.Web);
                if (Interpret(operationId, answer) is { } result)
                {
                    return result;
                }
            }

            LogUnclearAnswer(method, operationId, (int)response.StatusCode);
        }
        catch (Exception exception) when (IsMissingAnswer(exception, cancellationToken))
        {
            LogMissingAnswer(exception, method, operationId);
        }

        return ProviderOperationResult.Unknown.Instance;
    }

    /// <summary>Returns null when the answer does not follow the protocol.</summary>
    private static ProviderOperationResult? Interpret(Guid operationId, OperationResponse? answer)
    {
        if (answer is null || answer.OperationId != operationId || answer.Type is not (Capture or Release or Credit))
        {
            return null;
        }

        return answer.Status switch
        {
            "completed" when answer.Type == Release => new ProviderOperationResult.Confirmed(null),
            "completed" when answer.Amount?.ToMoney() is { } amount => new ProviderOperationResult.Confirmed(amount),
            // Without the hold the funds are already free, which is all that a release is for.
            "rejected" when answer.Type == Release && answer.Code is "hold_released" or "hold_expired" or "hold_not_found" =>
                new ProviderOperationResult.Confirmed(null),
            "rejected" when answer.Code is not null && RejectionCode.IsMatch(answer.Code) =>
                new ProviderOperationResult.Rejected(answer.Code),
            _ => null,
        };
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

    private sealed record OperationRequest(string Type, string? HoldId, string? AccountId, AmountDto? Amount);

    private sealed record OperationResponse(Guid OperationId, string? Type, string? Status, string? Code, AmountDto? Amount);

    private sealed record AmountDto(long MinorUnits, string? Currency)
    {
        public static AmountDto From(Money amount) => new(amount.MinorUnits, amount.Currency.Code);

        public Money? ToMoney() =>
            CashBridge.SharedKernel.Currency.FromCode(Currency) is { IsSuccess: true, Value: var currency }
                ? new Money(MinorUnits, currency)
                : null;
    }
}
