using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Participants;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>The Partner API as a bank uses it: with a real token and through HTTP.</summary>
public sealed class PartnerApiTests(PostgresFixture postgres) : IdentityTest(postgres), IAsyncLifetime
{
    private static readonly object Amount = new { minorUnits = 50_000, currency = "PLN" };

    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;
    private string _bank = "";
    private string _otherBank = "";

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await InitializeAsync();
        _host = Host();
        _client = _host.CreateClient();
        _bank = await TokenAsync(_client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        _otherBank = await TokenAsync(_client, "other-provider", OtherSecret);
    }

    [Fact]
    public async Task Claim_accepted_returnsWhatTheCustomerHasToConfirm()
    {
        var (status, body) = await ClaimAsync(await OpenAsync());

        status.ShouldBe(HttpStatusCode.OK);
        body.GetProperty("operationType").GetString().ShouldBe("Withdrawal");
        body.GetProperty("amount").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
        body.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("PLN");
        body.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(Api.Clock.GetUtcNow().AddSeconds(120));
        (await StatusAsync(IdOf(body))).ShouldBe("AwaitingAuthorization");
    }

    [Theory]
    [InlineData("authorize", "Authorized")]
    [InlineData("decline", "Declined")]
    [InlineData("cancel", "Cancelled")]
    public async Task Step_accepted_changesTheStatusOnce(string step, string expected)
    {
        var id = await StartAsync();
        var key = NewKey();

        var first = await StepAsync(id, step, key: key);
        var repeated = await StepAsync(id, step, key: key);
        var again = await StepAsync(id, step);

        first.Status.ShouldBe(HttpStatusCode.OK);
        first.Body.GetProperty("status").GetString().ShouldBe(expected);
        repeated.Body.GetRawText().ShouldBe(first.Body.GetRawText());
        again.Status.ShouldBe(HttpStatusCode.Conflict);
        CodeOf(again).ShouldBe("invalid_transition");
        (await StatusAsync(id)).ShouldBe(expected);
        (await HistoryAsync(id)).ShouldHaveSingleItem().Actor.ShouldBe("client:demo-bank");
    }

    [Fact]
    public async Task Authorize_afterTheDeadline_isRefusedAndSavesTheExpiration()
    {
        var id = await StartAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(120));
        (await StatusAsync(id)).ShouldBe("Expired");

        var late = await StepAsync(id, "authorize");

        late.Status.ShouldBe(HttpStatusCode.Conflict);
        CodeOf(late).ShouldBe("session_expired");
        (await HistoryAsync(id)).ShouldHaveSingleItem().To.ShouldBe(WithdrawalStatus.Expired);
    }

    [Theory]
    [InlineData(49_999, "PLN")]
    [InlineData(50_000, "EUR")]
    public async Task Authorize_withOtherAmount_isRefusedWithoutChange(long minorUnits, string currency)
    {
        var id = await StartAsync();

        var refused = await StepAsync(id, "authorize", new { holdReference = "hold-1", amount = new { minorUnits, currency } });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        CodeOf(refused).ShouldBe("amount_mismatch");
        (await StatusAsync(id)).ShouldBe("AwaitingAuthorization");
    }

    [Fact]
    public async Task ForeignTransaction_usedByAnotherBank_looksExactlyLikeAMissingOne()
    {
        var id = await StartAsync();

        foreach (var step in new[] { "", "authorize", "decline", "cancel" })
        {
            var foreign = await StepAsync(id, step, token: _otherBank);
            var missing = await StepAsync(Guid.NewGuid(), step, token: _otherBank);

            foreign.Status.ShouldBe(HttpStatusCode.NotFound);
            CodeOf(foreign).ShouldBe("transaction_not_found");
            WithoutTrace(foreign.Body).ShouldBe(WithoutTrace(missing.Body));
        }

        (await StatusAsync(id)).ShouldBe("AwaitingAuthorization");
    }

    [Fact]
    public async Task Operator_changingATransaction_isForbidden()
    {
        var id = await StartAsync();
        var @operator = await TokenAsync(_client, "operator", OperatorSecret);

        (await StepAsync(id, "authorize", token: @operator)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await ClaimAsync(await OpenAsync(), token: @operator)).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task SuspendedBank_cannotClaimButMayFinish()
    {
        var id = await StartAsync();
        var token = await OpenAsync();
        await using (var connection = await Postgres.OpenConnectionAsync(CancellationToken))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"UPDATE participants.participants SET is_active = false WHERE id = '{TestIdentity.Bank.Value}'";
            (await command.ExecuteNonQueryAsync(CancellationToken)).ShouldBe(1);
        }

        var refused = await ClaimAsync(token);

        refused.Status.ShouldBe(HttpStatusCode.Forbidden);
        CodeOf(refused).ShouldBe("participant_suspended");
        (await StepAsync(id, "authorize")).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("unknown", HttpStatusCode.NotFound, "session_not_found")]
    [InlineData("used", HttpStatusCode.Conflict, "session_already_claimed")]
    [InlineData("expired", HttpStatusCode.Conflict, "session_expired")]
    public async Task Claim_ofUnusableCode_isRefused(string kind, HttpStatusCode status, string code)
    {
        var token = kind == "unknown" ? "unknown" : await OpenAsync();
        if (kind == "used")
        {
            await ClaimAsync(token);
        }

        Api.Clock.Advance(TimeSpan.FromSeconds(kind == "expired" ? 120 : 0));

        var refused = await ClaimAsync(token);

        refused.Status.ShouldBe(status);
        CodeOf(refused).ShouldBe(code);
    }

    [Fact]
    public async Task ManyUnknownTokens_sent_areRefusedWith429()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => ClaimAsync("guess")));

        answers.Count(answer => answer.Status == HttpStatusCode.NotFound).ShouldBe(20);
        answers.Where(answer => answer.Status == HttpStatusCode.TooManyRequests)
            .Select(CodeOf).ShouldBe(Enumerable.Repeat("too_many_failed_claims", 5));
    }

    [Fact]
    public async Task ParallelAuthorizeAndCancel_ofOneTransaction_agreeWithTheSavedState()
    {
        for (var round = 0; round < 5; round++)
        {
            var id = await StartAsync();

            var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => StepAsync(id, i % 2 == 0 ? "authorize" : "cancel")));

            var winner = answers.Where(answer => answer.Status == HttpStatusCode.OK).ShouldHaveSingleItem();
            answers.Where(answer => answer.Status != HttpStatusCode.OK).ShouldAllBe(answer => CodeOf(answer) == "invalid_transition");
            var saved = await StatusAsync(id);
            winner.Body.GetProperty("status").GetString().ShouldBe(saved);
            (await HistoryAsync(id)).Count.ShouldBe(1);
            (await QueryAsync(context => context.Set<OutboxMessage>()
                .CountAsync(message => EF.Functions.JsonContains(message.Payload, $$"""{"transactionId":"{{id}}"}"""), CancellationToken)))
                .ShouldBe(saved == "Authorized" ? 1 : 0);
        }
    }

    [Fact]
    public async Task HundredsOfClaims_atOnce_neverExhaustTheConnections()
    {
        var tokens = await Task.WhenAll(Enumerable.Range(0, 250).Select(_ => OpenAsync()));

        var claims = Task.WhenAll(tokens.Select(token => ClaimAsync(token)));
        var answers = await claims.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken);

        answers.ShouldAllBe(answer => answer.Status == HttpStatusCode.OK || answer.Status == HttpStatusCode.TooManyRequests);
        var accepted = answers.Count(answer => answer.Status == HttpStatusCode.OK);
        accepted.ShouldBeGreaterThanOrEqualTo(140);
        (await QueryAsync(context => context.Withdrawals.CountAsync(CancellationToken))).ShouldBe(accepted);
    }

    private static string NewKey() => Guid.NewGuid().ToString();

    private static Guid IdOf(JsonElement body) => body.GetProperty("transactionId").GetGuid();

    private static string? CodeOf((HttpStatusCode Status, JsonElement Body) answer) => answer.Body.GetProperty("code").GetString();

    private static string WithoutTrace(JsonElement problem) =>
        string.Join('|', problem.EnumerateObject().Where(property => property.Name != "traceId").Select(property => property.ToString()));

    private async Task<Guid> StartAsync() => IdOf((await ClaimAsync(await OpenAsync())).Body);

    private async Task<string> OpenAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<ISessions>()
            .OpenAsync(DeviceId.New(), OperationType.Withdrawal, new Money(50_000, Currency.PLN), CancellationToken);

        return opened.Value.QrContent[ApiFactory.QrPrefix.Length..];
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> ClaimAsync(string sessionToken, string? token = null) =>
        SendJsonAsync(HttpMethod.Post, "/v1/partner/sessions/claim", new { token = sessionToken, customerRef = "customer-1" }, token, NewKey());

    /// <summary>An empty step reads the transaction.</summary>
    private Task<(HttpStatusCode Status, JsonElement Body)> StepAsync(
        Guid id, string step, object? body = null, string? token = null, string? key = null) => step == ""
        ? SendJsonAsync(HttpMethod.Get, $"/v1/partner/transactions/{id}", null, token, null)
        : SendJsonAsync(
            HttpMethod.Post,
            $"/v1/partner/transactions/{id}/{step}",
            body ?? (step == "authorize" ? new { holdReference = "hold-1", amount = Amount } : null),
            token,
            key ?? NewKey());

    private async Task<string?> StatusAsync(Guid id) => (await StepAsync(id, "")).Body.GetProperty("status").GetString();

    private async Task<(HttpStatusCode Status, JsonElement Body)> SendJsonAsync(
        HttpMethod method, string path, object? body, string? token, string? key)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? _bank);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _client.SendAsync(request, CancellationToken);

        return (response.StatusCode, await JsonAsync(response));
    }

    private Task<List<WithdrawalEvent>> HistoryAsync(Guid id) => QueryAsync(context =>
        context.Set<WithdrawalEvent>().Where(entry => entry.WithdrawalId == new TransactionId(id)).ToListAsync(CancellationToken));

    private async Task<T> QueryAsync<T>(Func<TransactionsDbContext, Task<T>> query)
    {
        await using var scope = _host.Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<TransactionsDbContext>());
    }
}
