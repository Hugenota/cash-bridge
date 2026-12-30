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
    public Task CheckSessionAsync(CancellationToken cancellationToken) => ReadAsync<object>("admin/participants", cancellationToken);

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

    /// <summary>For addresses that always exist.</summary>
    private async Task<T> ReadListAsync<T>(string path, CancellationToken cancellationToken)
        where T : class =>
        await ReadAsync<T>(path, cancellationToken) ?? throw new AdminApiException("The API gave nothing.");

    /// <returns>Null when the API does not know the thing.</returns>
    /// <exception cref="AdminApiException">The API did not answer, or it refused. <see cref="SessionWatch"/> knows more.</exception>
    private async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var response = await SendAsync(path, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new AdminApiException("The API did not give the data.", exception);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, CancellationToken cancellationToken)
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
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                response.Dispose();
                watch.Report(SessionState.Refused);

                throw new AdminApiException("The employee has no access.");
            }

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
}

/// <summary>There is no data to show. The message is only for logs.</summary>
internal sealed class AdminApiException(string message, Exception? innerException = null) : Exception(message, innerException);
