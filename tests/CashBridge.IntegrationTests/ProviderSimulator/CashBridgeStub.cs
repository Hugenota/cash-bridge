using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>The Partner API as the plan describes it (3.6), with one open session per token.</summary>
internal sealed class CashBridgeStub : HttpMessageHandler
{
    public const string ClientSecret = "test-client-secret";
    public static readonly string Token = new('t', 43);

    private readonly ConcurrentDictionary<string, bool> _seenKeys = new();

    public string? Status { get; set; }

    /// <summary>The only token that is accepted. A new value plays a restart that forgets the earlier tokens.</summary>
    public string AccessToken { get; set; } = "test-access-token";

    public string TransactionId { get; } = Guid.CreateVersion7().ToString();

    public long Amount { get; set; } = 50_000;

    public string Currency { get; set; } = "PLN";

    /// <summary>Changes the session before it is sent, to play an answer outside the agreement.</summary>
    public Action<JsonObject> ChangeClaimed { get; set; } = _ => { };

    /// <summary>When set, the consent is refused and the transaction is found in this state.</summary>
    public string? RefuseConsentIn { get; set; }

    /// <summary>The next requests to an address that ends with the key fail after CashBridge handled them.</summary>
    public ConcurrentDictionary<string, int> LostAnswers { get; } = new();

    /// <summary>The next requests to an address that ends with the key get these answers and are not handled.</summary>
    public ConcurrentDictionary<string, ConcurrentQueue<HttpResponseMessage>> OtherAnswers { get; } = new();

    public ConcurrentQueue<(string Path, string? IdempotencyKey, JsonObject? Body)> Requests { get; } = [];

    public int CountOf(string action) => Requests.Count(request => request.Path.EndsWith(action, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/connect/token")
        {
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((path, null, null));

            return form.Contains($"client_secret={ClientSecret}", StringComparison.Ordinal)
                && form.Contains("grant_type=client_credentials", StringComparison.Ordinal)
                ? Json(new { access_token = AccessToken, expires_in = 600, token_type = "Bearer" })
                : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        if (request.Headers.Authorization?.ToString() != $"Bearer {AccessToken}")
        {
            return Problem(401, "unauthorized");
        }

        var key = request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        Requests.Enqueue((path, key, body));

        var action = path.Split('/')[^1];
        if (OtherAnswers.TryGetValue(action, out var answers) && answers.TryDequeue(out var answer))
        {
            return answer;
        }

        var response = Handle(request.Method, path, key, body);
        if (LostAnswers.TryGetValue(action, out var count) && count > 0)
        {
            LostAnswers[action] = count - 1;
            throw new HttpRequestException("The connection was reset.");
        }

        return response;
    }

    private HttpResponseMessage Handle(HttpMethod method, string path, string? key, JsonObject? body)
    {
        if (method == HttpMethod.Get)
        {
            return path == $"/v1/partner/transactions/{TransactionId}" ? Json(Transaction()) : Problem(404, "transaction_not_found");
        }

        if (key is null)
        {
            return Problem(400, "idempotency_key_required");
        }

        if (!path.EndsWith("/claim", StringComparison.Ordinal) && !path.Contains(TransactionId, StringComparison.Ordinal))
        {
            return Problem(404, "transaction_not_found");
        }

        var repeated = !_seenKeys.TryAdd($"{path} {key}", true);
        switch (path.Split('/')[^1])
        {
            case "claim" when repeated:
                return Json(Claimed());
            case "claim" when (string?)body!["token"] != Token || Status is not null:
                return Problem(409, "session_expired");
            case "claim":
                Status = "AwaitingAuthorization";
                return Json(Claimed());
            case "authorize" when RefuseConsentIn is not null:
                Status = RefuseConsentIn;
                return Problem(409, "invalid_transition");
            case "authorize" when repeated && Status == "Authorized":
                return Json(Transaction());
            case "authorize" when Status == "Expired":
                return Problem(409, "session_expired");
            case "authorize" when Status == "AwaitingAuthorization":
                Status = "Authorized";
                return Json(Transaction());
            case "decline" when Status == "AwaitingAuthorization":
                Status = "Declined";
                return Json(Transaction());
            default:
                return Problem(409, "invalid_transition");
        }
    }

    private JsonObject Claimed()
    {
        var session = JsonSerializer.SerializeToNode(new
        {
            transactionId = TransactionId,
            operationType = "Withdrawal",
            amount = new { minorUnits = Amount, currency = Currency },
            operatorName = "Demo Operator",
            deviceAddress = "1 Test Street",
            expiresAt = "2026-01-01T12:02:00Z",
        })!.AsObject();
        ChangeClaimed(session);

        return session;
    }

    private object Transaction() =>
        new { transactionId = TransactionId, status = Status, amount = new { minorUnits = Amount, currency = Currency } };

    private static HttpResponseMessage Json(object body) => new() { Content = JsonContent.Create(body) };

    public static HttpResponseMessage Problem(int status, string code, int? retryAfter = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = JsonContent.Create(new { status, code }) };
        response.Headers.RetryAfter = retryAfter is { } seconds ? new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds)) : null;

        return response;
    }
}
