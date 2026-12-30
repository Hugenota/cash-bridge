using System.Text.Json;
using CashBridge.Simulators.Provider.Customers;
using CashBridge.Simulators.Provider.Failures;

namespace CashBridge.Simulators.Provider.Platform;

internal sealed record AmountDto(long MinorUnits, string Currency);

internal sealed record ClaimedSession(
    Guid TransactionId,
    string? OperationType,
    AmountDto? Amount,
    string? OperatorName,
    string? DeviceAddress,
    DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// The bank asks for consent only when it can show who pays out, where and how much. Deposits are not supported yet.
    /// </summary>
    public bool IsCompleteWithdrawal() =>
        TransactionId != Guid.Empty
        && OperationType == "Withdrawal"
        && Amount is { MinorUnits: > 0, Currency.Length: 3 }
        && !string.IsNullOrWhiteSpace(OperatorName)
        && OperatorName.Length <= Payment.MaxOperatorName
        && !string.IsNullOrWhiteSpace(DeviceAddress)
        && DeviceAddress.Length <= Payment.MaxDeviceAddress
        && ExpiresAt != default;
}

/// <summary>Calls the Partner API of CashBridge. No method throws when CashBridge does not answer.</summary>
internal sealed partial class PartnerApiClient(
    IHttpClientFactory httpClients, BankFailures failures, TimeProvider clock, ILogger<PartnerApiClient> logger)
{
    public const string HttpClientName = "cashbridge";
    private const int LostClaims = 3;
    private static readonly TimeSpan ShortestWait = TimeSpan.FromSeconds(1);

    /// <summary>The customer looks at the screen during all of it.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    /// <summary>Returns a complete withdrawal session, or the reason of the refusal.</summary>
    public async Task<(ClaimedSession? Session, string? Error)> ClaimAsync(
        string token, string customerRef, CancellationToken cancellationToken)
    {
        // A token works once, so a repeated request must carry the same key to receive the lost answer.
        var key = Guid.CreateVersion7();
        var waited = TimeSpan.Zero;
        for (var lost = 0; lost < LostClaims;)
        {
            var (status, body, retryAfter) = await SendAsync(
                HttpMethod.Post, "v1/partner/sessions/claim", key, new { token, customerRef }, cancellationToken);
            if (status is >= 200 and < 300 && Read<ClaimedSession>(body) is { } session)
            {
                return session.IsCompleteWithdrawal() ? (session, null) : (null, "session_not_supported");
            }

            var code = Read<Problem>(body)?.Code;
            if (IsWorthWaiting(status, code))
            {
                var wait = retryAfter > ShortestWait ? retryAfter.Value : ShortestWait;
                waited += wait;
                if (waited > LongestWait)
                {
                    break;
                }

                await Task.Delay(wait, clock, cancellationToken);
            }
            else if (status is >= 400 and < 500 && code is not null)
            {
                return (null, code);
            }
            else
            {
                lost++;
            }
        }

        return (null, "cashbridge_unavailable");
    }

    /// <summary>The first attempt is still running, or there were too many requests. Neither says anything about the QR code.</summary>
    private static bool IsWorthWaiting(int? status, string? code) =>
        code == "idempotency_request_in_progress"
        || (status == StatusCodes.Status429TooManyRequests && code != "too_many_failed_claims");

    /// <summary>Returns true only when CashBridge accepted the consent. False does not mean that it was refused.</summary>
    public async Task<bool> AuthorizeAsync(
        Guid transactionId, Guid idempotencyKey, Guid hold, AmountDto amount, CancellationToken cancellationToken)
    {
        var (status, _, _) = await SendOnceAsync(idempotencyKey);
        if (failures.Take(BankFailure.DuplicateCallback) is { } duplicate)
        {
            await SendOnceAsync(duplicate.NewKey == true ? Guid.CreateVersion7() : idempotencyKey);
        }

        return status is >= 200 and < 300;

        Task<(int? Status, byte[] Body, TimeSpan? RetryAfter)> SendOnceAsync(Guid key) => SendAsync(
            HttpMethod.Post,
            $"v1/partner/transactions/{transactionId}/authorize",
            key,
            new { holdReference = hold.ToString(), amount },
            cancellationToken);
    }

    public Task DeclineAsync(Guid transactionId, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, $"v1/partner/transactions/{transactionId}/decline", Guid.CreateVersion7(), null, cancellationToken);

    /// <summary>Returns null when the state is not known.</summary>
    public async Task<string?> GetStatusAsync(Guid transactionId, CancellationToken cancellationToken)
    {
        var (status, body, _) = await SendAsync(
            HttpMethod.Get, $"v1/partner/transactions/{transactionId}", null, null, cancellationToken);

        return status == 200 ? Read<Transaction>(body)?.Status : null;
    }

    private async Task<(int? Status, byte[] Body, TimeSpan? RetryAfter)> SendAsync(
        HttpMethod method, string path, Guid? idempotencyKey, object? body, CancellationToken cancellationToken)
    {
        try
        {
            using var http = httpClients.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(method, path);
            request.Content = body is null ? null : JsonContent.Create(body);
            if (idempotencyKey is not null)
            {
                request.Headers.Add("Idempotency-Key", idempotencyKey.ToString());
            }

            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                LogRefusal(method, path, (int)response.StatusCode);
            }

            return (
                (int)response.StatusCode,
                await response.Content.ReadAsByteArrayAsync(cancellationToken),
                response.Headers.RetryAfter?.Delta);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or OperationCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            LogNoAnswer(exception, method, path);

            return (null, [], null);
        }
    }

    private static T? Read<T>(byte[] body)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(LogLevel.Warning, "CashBridge answered {Method} {Path} with status {StatusCode}")]
    private partial void LogRefusal(HttpMethod method, string path, int statusCode);

    [LoggerMessage(LogLevel.Warning, "CashBridge did not answer {Method} {Path}")]
    private partial void LogNoAnswer(Exception exception, HttpMethod method, string path);

    private sealed record Problem(string? Code);

    private sealed record Transaction(string? Status);
}
