using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using CashBridge.Simulators.Device.Journal;

namespace CashBridge.Simulators.Device.Platform;

/// <summary>
/// The device's side of the API. A refusal is an answer, see <see cref="Answer{T}"/>. Everything that leaves the outcome open
/// is a <see cref="PlatformUnavailableException"/>: the request may have been carried out, so it must be repeated unchanged.
/// </summary>
internal sealed class PlatformClient(IHttpClientFactory httpClients)
{
    public const string HttpClientName = "cashbridge";

    /// <summary>Whether the last request got an answer.</summary>
    public bool IsReachable { get; private set; }

    public Task<Answer<Registration>> RegisterAsync(string code, string publicKey, CancellationToken cancellationToken) =>
        SendAsync<Registration>(HttpMethod.Post, "v1/device/registration", new { code, publicKey }, null, cancellationToken, DeviceTokens.HttpClientName);

    public Task<Answer<OwnState>> GetOwnStateAsync(CancellationToken cancellationToken) =>
        SendAsync<OwnState>(HttpMethod.Get, "v1/device", null, null, cancellationToken);

    public Task<Answer<OpenedSession>> OpenSessionAsync(Money amount, string key, CancellationToken cancellationToken) =>
        SendAsync<OpenedSession>(HttpMethod.Post, "v1/device/sessions", new { operationType = "Withdrawal", amount }, key, cancellationToken);

    public Task<Answer<SessionState>> GetSessionAsync(Guid id, CancellationToken cancellationToken) =>
        SendAsync<SessionState>(HttpMethod.Get, $"v1/device/sessions/{id}", null, null, cancellationToken);

    public Task<Answer<SessionState>> CancelSessionAsync(Guid id, string key, CancellationToken cancellationToken) =>
        SendAsync<SessionState>(HttpMethod.Post, $"v1/device/sessions/{id}/cancel", null, key, cancellationToken);

    public Task<Answer<List<PendingCommand>>> GetPendingAsync(CancellationToken cancellationToken) =>
        SendAsync<List<PendingCommand>>(HttpMethod.Get, "v1/device/commands/pending", null, null, cancellationToken);

    public Task<Answer<PendingCommand>> ClaimAsync(Guid commandId, string key, CancellationToken cancellationToken) =>
        SendAsync<PendingCommand>(HttpMethod.Post, $"v1/device/commands/{commandId}/claim", null, key, cancellationToken);

    public Task<Answer<object>> ReportAsync(Guid commandId, byte[] entry, byte[] signature, CancellationToken cancellationToken) =>
        SendAsync<object>(HttpMethod.Post, $"v1/device/commands/{commandId}/result", new { entry, signature }, null, cancellationToken);

    private async Task<Answer<T>> SendAsync<T>(
        HttpMethod method, string path, object? body, string? key, CancellationToken cancellationToken, string client = HttpClientName)
        where T : class
    {
        try
        {
            using var http = httpClients.CreateClient(client);
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
            request.Content = body is null ? null : JsonContent.Create(body);
            if (key is not null)
            {
                request.Headers.Add("Idempotency-Key", key);
            }

            using var response = await http.SendAsync(request, cancellationToken);
            var answer = await ReadAsync<T>(response, cancellationToken);
            IsReachable = true;

            return answer;
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException or IOException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            IsReachable = false;

            throw new PlatformUnavailableException($"No usable answer to {method} {path}: {exception.Message}", exception);
        }
    }

    private static async Task<Answer<T>> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        if (response.IsSuccessStatusCode)
        {
            return new Answer<T>(
                response.StatusCode == HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<T>(cancellationToken), null);
        }

        // 401 passes with a new token. The others are temporary by definition.
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)response.StatusCode >= 500)
        {
            throw new HttpRequestException($"The answer was {(int)response.StatusCode}.");
        }

        var code = response.StatusCode == HttpStatusCode.Forbidden
            ? Refusals.Forbidden
            : (await response.Content.ReadFromJsonAsync<Problem>(cancellationToken))?.Code;

        return new Answer<T>(null, code ?? throw new JsonException("A refusal without a code."));
    }

    private sealed record Problem(string? Code);
}

internal sealed class PlatformUnavailableException(string message, Exception inner) : Exception(message, inner);

/// <summary>The content of a success, or the code of a refusal.</summary>
internal sealed record Answer<T>(T? Value, string? Refusal)
    where T : class;

internal static class Refusals
{
    /// <summary>The device or its operator is suspended.</summary>
    public const string Forbidden = "forbidden";

    public const string DeviceBusy = "device_busy";
    public const string KeyInvalid = "public_key_invalid";
}

internal sealed record Registration([property: JsonRequired] Guid DeviceId);

internal sealed record OwnState(
    [property: JsonRequired] string OperatorName, [property: JsonRequired] string Address, [property: JsonRequired] bool IsActive);

[JsonConverter(typeof(JsonStringEnumConverter<SessionStatus>))]
internal enum SessionStatus
{
    WaitingForScan,
    WaitingForConsent,
    Authorized,
    Ended,
}

internal sealed record OpenedSession(
    [property: JsonRequired] Guid SessionId, [property: JsonRequired] string QrContent, [property: JsonRequired] DateTimeOffset ExpiresAt);

internal sealed record SessionState([property: JsonRequired] SessionStatus Status, DateTimeOffset? ExpiresAt);

internal sealed record PendingCommand(
    [property: JsonRequired] Guid CommandId,
    [property: JsonRequired] Guid TransactionId,
    [property: JsonRequired] Money Amount,
    [property: JsonRequired] DateTimeOffset ClaimDeadline);
