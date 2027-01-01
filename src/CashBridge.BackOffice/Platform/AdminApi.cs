using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CashBridge.BackOffice.Identity;
using Microsoft.AspNetCore.Components.Authorization;

namespace CashBridge.BackOffice.Platform;

/// <summary>Calls the API in the name of the employee who looks at the screen.</summary>
internal sealed class AdminApi(
    IHttpClientFactory httpClients,
    AccessTokens tokens,
    StaffSessions sessions,
    SessionWatch watch,
    AuthenticationStateProvider authentication,
    TimeProvider clock)
{
    public const string HttpClientName = "cashbridge-admin";

    /// <summary>A refusal so soon after the login would repeat itself after another one.</summary>
    private static readonly TimeSpan JustSignedIn = TimeSpan.FromSeconds(10);

    /// <summary>Notices the end of the session and a lost role also on a screen that asks the API for nothing.</summary>
    public Task CheckSessionAsync(CancellationToken cancellationToken) => ReadAsync<object>("admin/me", cancellationToken);

    /// <param name="query">Built by the filter of the list, with the question mark.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    public Task<TransactionPage> GetTransactionsAsync(string query, CancellationToken cancellationToken) =>
        ReadListAsync<TransactionPage>("admin/transactions" + query, cancellationToken);

    /// <summary>The number of transactions in every state.</summary>
    public Task<TransactionCounts> CountTransactionsAsync(string query, CancellationToken cancellationToken) =>
        ReadListAsync<TransactionCounts>("admin/transactions/counts" + query, cancellationToken);

    /// <returns>Null when there is no such transaction.</returns>
    public Task<TransactionDetails?> FindTransactionAsync(Guid id, CancellationToken cancellationToken) =>
        ReadAsync<TransactionDetails>($"admin/transactions/{id}", cancellationToken);

    public Task<IReadOnlyList<Device>> GetDevicesAsync(CancellationToken cancellationToken) =>
        ReadListAsync<IReadOnlyList<Device>>("admin/devices", cancellationToken);

    public Task<IReadOnlyList<Participant>> GetParticipantsAsync(CancellationToken cancellationToken) =>
        ReadListAsync<IReadOnlyList<Participant>>("admin/participants", cancellationToken);

    public Task<CaseList> GetCasesAsync(bool closed, int page, int pageSize, CancellationToken cancellationToken) =>
        ReadListAsync<CaseList>($"admin/cases?closed={(closed ? "true" : "false")}&page={page}&pageSize={pageSize}", cancellationToken);

    /// <returns>Null when there is no such case.</returns>
    public Task<CaseDetails?> FindCaseAsync(Guid id, CancellationToken cancellationToken) =>
        ReadAsync<CaseDetails>($"admin/cases/{id}", cancellationToken);

    /// <exception cref="AdminApiException">Nobody knows whether the step was saved. It is safe to send the same one again.</exception>
    public Task<CaseAnswer> ChangeCaseAsync(Guid id, CaseStep step, CancellationToken cancellationToken) => TryAsync(
        async () =>
        {
            using var response = await SendAsync(
                () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Post, $"admin/cases/{id}/{step.Name}")
                    {
                        Content = JsonContent.Create(step.Body),
                    };
                    request.Headers.Add("Idempotency-Key", step.Key.ToString());

                    return request;
                },
                cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return new CaseAnswer(await response.Content.ReadFromJsonAsync<CaseDetails>(cancellationToken), null);
            }

            // A role that cannot decide can still read, so this is not the end of the access.
            var refusal = await ReadRefusalAsync(response, cancellationToken)
                ?? (response.StatusCode == HttpStatusCode.Forbidden ? "forbidden" : null);

            return refusal is null || (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests
                ? throw new AdminApiException($"The API answered {(int)response.StatusCode}.")
                : new CaseAnswer(null, refusal);
        },
        cancellationToken);

    private static async Task<string?> ReadRefusalAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/problem+json")
        {
            return null;
        }

        return (await response.Content.ReadFromJsonAsync<Problem>(cancellationToken))?.Code;
    }

    /// <summary>For addresses that always exist.</summary>
    private async Task<T> ReadListAsync<T>(string path, CancellationToken cancellationToken)
        where T : class =>
        await ReadAsync<T>(path, cancellationToken) ?? throw new AdminApiException("The API gave nothing.");

    /// <returns>Null when the API does not know the thing.</returns>
    /// <exception cref="AdminApiException">The API did not answer, or it refused. <see cref="SessionWatch"/> knows more.</exception>
    private Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
        where T : class => TryAsync(
        async () =>
        {
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                watch.Report(SessionState.Refused);

                throw new AdminApiException("The employee has no access.");
            }

            response.EnsureSuccessStatusCode();

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        },
        cancellationToken);

    private static async Task<T> TryAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AdminApiException("The API did not give the data.", exception);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, CancellationToken cancellationToken)
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        string? refused = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (sessions.Find(user) is not { } session
                || await tokens.GetAsync(session, refused, cancellationToken) is not { } token)
            {
                break;
            }

            using var http = httpClients.CreateClient(HttpClientName);
            using var request = create();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                return response;
            }

            // The API may have changed its keys. One new token is enough to find out.
            response.Dispose();
            refused = token;
            if (attempt == 1)
            {
                sessions.End(session);
                if (clock.GetUtcNow() - session.StartedAt < JustSignedIn)
                {
                    watch.Report(SessionState.Refused);

                    throw new AdminApiException("The API does not accept a new session.");
                }
            }
        }

        watch.Report(SessionState.Ended);

        throw new AdminApiException("The session has ended.");
    }

    private sealed record Problem(string? Code);
}

/// <summary>There is no data to show. The message is only for logs.</summary>
internal sealed class AdminApiException(string message, Exception? innerException = null) : Exception(message, innerException);
