using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.Devices;
using CashBridge.IntegrationTests.Devices;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Providers;
using CashBridge.Reconciliation;
using CashBridge.Sessions;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>Talks to the API as a bank or a device does: with a real token and through HTTP.</summary>
public abstract class TransactionsApiTest(PostgresFixture postgres) : CommandTest(postgres), IAsyncLifetime
{
    private protected static readonly object Amount = new { minorUnits = 50_000, currency = "PLN" };

    private protected string BankToken { get; private set; } = "";

    /// <summary>The bank that captures and releases the held funds.</summary>
    private protected DemoBankServer BankServer { get; private set; } = null!;

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        BankServer = await DemoBankServer.StartAsync(CancellationToken);
        await InitializeAsync();
        BankToken = await TokenAsync(Caller, TestIdentity.BankClientId, TestIdentity.BankSecret);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await DisposeAsync();
        await BankServer.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected override Dictionary<string, string?> Settings() => new(base.Settings())
    {
        [$"Providers:{TestIdentity.Bank.Value}:Adapter"] = "DemoBank",
        [$"Providers:{TestIdentity.Bank.Value}:BaseAddress"] = BankServer.Address.ToString(),
        [$"Providers:{TestIdentity.Bank.Value}:ApiKey"] = TestIdentity.NewSecret(),
    };

    private protected static string RequestKey() => Guid.NewGuid().ToString();

    private protected static Guid IdOf(JsonElement body) => body.GetProperty("transactionId").GetGuid();

    private protected static string? CodeOf(ApiAnswer answer) => answer.Body.GetProperty("code").GetString();

    private protected static string WithoutTrace(JsonElement problem) =>
        string.Join('|', problem.EnumerateObject().Where(property => property.Name != "traceId").Select(property => property.ToString()));

    private protected Task<ApiAnswer> ClaimAsync(string sessionToken, string? token = null) => SendJsonAsync(
        HttpMethod.Post, "/v1/partner/sessions/claim", new { token = sessionToken, customerRef = "customer-1" }, token ?? BankToken, RequestKey());

    /// <summary>An empty step reads the transaction.</summary>
    private protected Task<ApiAnswer> StepAsync(Guid id, string step, object? body = null, string? token = null, string? key = null) => step == ""
        ? SendJsonAsync(HttpMethod.Get, $"/v1/partner/transactions/{id}", null, token ?? BankToken, null)
        : SendJsonAsync(
            HttpMethod.Post,
            $"/v1/partner/transactions/{id}/{step}",
            body ?? (step == "authorize" ? new { holdReference = "hold-1", amount = Amount } : null),
            token ?? BankToken,
            key ?? RequestKey());

    private protected async Task<string?> StatusAsync(Guid id) => (await StepAsync(id, "")).Body.GetProperty("status").GetString();

    private protected async Task<ApiAnswer> SendJsonAsync(HttpMethod method, string path, object? body, string token, string? key)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        using var response = await Caller.SendAsync(request, CancellationToken);

        return new ApiAnswer(response.StatusCode, await JsonAsync(response), response.Headers.RetryAfter?.Delta);
    }

    /// <summary>Does all the background work that is due, without moving the clock.</summary>
    private protected async Task SettleAsync()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (await QueryAsync(context => context.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM transactions.outbox_messages WHERE status = 'Pending')
                OR EXISTS (SELECT 1 FROM devices.outbox_messages WHERE status = 'Pending')
                OR EXISTS (SELECT 1 FROM sessions.outbox_messages WHERE status = 'Pending')
                OR EXISTS (SELECT 1 FROM reconciliation.outbox_messages WHERE status = 'Pending')
                OR EXISTS (SELECT 1 FROM transactions.withdrawals WHERE next_provider_attempt_at <= {Api.Clock.GetUtcNow()} OR deadline_at <= {Api.Clock.GetUtcNow()}) AS "Value"
            """).SingleAsync(limit.Token)))
        {
            await Server.Services.GetRequiredService<OutboxDispatcher<SessionsDbContext>>().DispatchBatchAsync(limit.Token);
            await Server.Services.GetRequiredService<OutboxDispatcher<TransactionsDbContext>>().DispatchBatchAsync(limit.Token);
            await Server.Services.GetRequiredService<OutboxDispatcher<DevicesDbContext>>().DispatchBatchAsync(limit.Token);
            await Server.Services.GetRequiredService<OutboxDispatcher<ReconciliationDbContext>>().DispatchBatchAsync(limit.Token);
            await Server.Services.GetRequiredService<WithdrawalDeadlines>().RunDueAsync(limit.Token);
            await Server.Services.GetRequiredService<ProviderOperations>().RunDueAsync(limit.Token);
        }
    }

    private protected async Task<T> QueryAsync<T>(Func<TransactionsDbContext, Task<T>> query)
    {
        await using var scope = Server.Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<TransactionsDbContext>());
    }

    private protected sealed record ApiAnswer(HttpStatusCode Status, JsonElement Body, TimeSpan? RetryAfter);
}
