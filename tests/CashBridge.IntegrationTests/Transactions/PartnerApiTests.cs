using System.Net;
using CashBridge.Devices;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>The Partner API as a bank uses it.</summary>
public sealed class PartnerApiTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    [Fact]
    public async Task Claim_accepted_returnsWhatTheCustomerHasToConfirm()
    {
        var (status, body, _) = await ClaimAsync(await OpenAsync());

        status.ShouldBe(HttpStatusCode.OK);
        body.GetProperty("operationType").GetString().ShouldBe("Withdrawal");
        body.GetProperty("amount").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
        body.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("PLN");
        body.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(Api.Clock.GetUtcNow().AddSeconds(120));
        body.GetProperty("operatorName").GetString().ShouldBe("Operator <script>");
        body.GetProperty("deviceAddress").GetString().ShouldBe("1 Test Street");
        (await StatusAsync(IdOf(body))).ShouldBe("AwaitingAuthorization");
    }

    [Theory]
    [InlineData("authorize", "Authorized")]
    [InlineData("decline", "Declined")]
    [InlineData("cancel", "Cancelled")]
    public async Task Step_accepted_changesTheStatusOnce(string step, string expected)
    {
        var id = await StartAsync();
        var key = RequestKey();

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
        var otherBank = await TokenAsync(Caller, "other-provider", OtherSecret);

        foreach (var step in new[] { "", "authorize", "decline", "cancel" })
        {
            var foreign = await StepAsync(id, step, token: otherBank);
            var missing = await StepAsync(Guid.NewGuid(), step, token: otherBank);

            foreign.Status.ShouldBe(HttpStatusCode.NotFound);
            CodeOf(foreign).ShouldBe("transaction_not_found");
            WithoutTrace(foreign.Body).ShouldBe(WithoutTrace(missing.Body));
        }

        (await StatusAsync(id)).ShouldBe("AwaitingAuthorization");
    }

    [Fact]
    public async Task Operator_readingATransaction_seesOnlyTheOnesOfItsDevices()
    {
        var id = await StartAsync();
        var @operator = await TokenAsync(Caller, "operator", OperatorSecret);

        var own = await StepAsync(id, "", token: @operator);
        await QueryAsync(context => context.Database.ExecuteSqlAsync($"UPDATE devices.devices SET operator_id = {TestIdentity.Bank.Value}", CancellationToken));
        var foreign = await StepAsync(id, "", token: @operator);

        own.Status.ShouldBe(HttpStatusCode.OK);
        own.Body.GetRawText().ShouldBe((await StepAsync(id, "")).Body.GetRawText());
        foreign.Status.ShouldBe(HttpStatusCode.NotFound);
        CodeOf(foreign).ShouldBe("transaction_not_found");
    }

    [Fact]
    public async Task Operator_changingATransaction_isForbidden()
    {
        var id = await StartAsync();
        var @operator = await TokenAsync(Caller, "operator", OperatorSecret);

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

            var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => i % 2 == 0
                ? StepAsync(id, "authorize", new { holdReference = $"hold-{round}", amount = Amount })
                : StepAsync(id, "cancel")));

            var accepted = answers.Where(answer => answer.Status == HttpStatusCode.OK)
                .Select(answer => answer.Body.GetProperty("status").GetString()).ToList();
            answers.Where(answer => answer.Status != HttpStatusCode.OK).ShouldAllBe(answer => CodeOf(answer) == "invalid_transition");

            // A consent may still be cancelled, because no device has taken the command over.
            var authorized = accepted.Contains("Authorized");
            accepted.ShouldBe(authorized ? ["Authorized", "Reversing"] : ["Cancelled"], ignoreOrder: true);
            await SettleAsync();
            (await StatusAsync(id)).ShouldBe(authorized ? "Reversed" : "Cancelled");
            (await QueryAsync(context => context.Set<OutboxMessage>()
                .CountAsync(message => EF.Functions.JsonContains(message.Payload, $$"""{"transactionId":"{{id}}"}"""), CancellationToken)))
                .ShouldBe(authorized ? 1 : 0);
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

    private async Task<Guid> StartAsync() => IdOf((await ClaimAsync(await OpenAsync())).Body);

    /// <summary>Opens a session at a new device and returns the token from its code.</summary>
    private async Task<string> OpenAsync()
    {
        await using var scope = Server.Services.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<DevicesDbContext>();
        var device = new Device
        {
            Id = DeviceId.New(),
            OperatorId = Operator,
            Type = DeviceType.Atm,
            Address = "1 Test Street",
            Capabilities = new DeviceCapabilities(CanDispense: true, CanAccept: false, CanDisplayCode: true),
            Currencies = [Currency.PLN],
        };
        devices.Add(device);
        await devices.SaveChangesAsync(CancellationToken);
        var opened = await scope.ServiceProvider.GetRequiredService<ISessions>()
            .OpenAsync(device.Id, OperationType.Withdrawal, new Money(50_000, Currency.PLN), CancellationToken);

        return opened.Value.QrContent[ApiFactory.QrPrefix.Length..];
    }

    private Task<List<WithdrawalEvent>> HistoryAsync(Guid id) => QueryAsync(context =>
        context.Set<WithdrawalEvent>().Where(entry => entry.WithdrawalId == new TransactionId(id)).ToListAsync(CancellationToken));
}
