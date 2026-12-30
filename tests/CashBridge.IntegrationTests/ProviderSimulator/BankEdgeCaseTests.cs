extern alias ProviderSimulator;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>Less usual requests to the bank and answers of CashBridge that do not follow the agreement.</summary>
public sealed class BankEdgeCaseTests(PostgresFixture postgres) : BankTest(postgres)
{
    private static readonly string Qr = QrPrefix + CashBridgeStub.Token;

    [Fact]
    public async Task Claim_lostThenBusyThenLimited_endsInPaymentWithOneKey()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.LostAnswers["claim"] = 1;
        CashBridge.ChangeClaimed = _ => CashBridge.OtherAnswers["claim"] = new(
        [
            CashBridgeStub.Problem(409, "idempotency_request_in_progress", 5),
            CashBridgeStub.Problem(429, "too_many_requests", 10),
            CashBridgeStub.Problem(409, "idempotency_request_in_progress"),
        ]);
        var started = Clock.GetUtcNow();

        var outcome = await PassTimeAsync(Payments.ScanAsync(account, Qr, CancellationToken));

        outcome.ErrorCode.ShouldBeNull();
        outcome.Payment!.Status.ShouldBe(PaymentStatus.AwaitingConsent);
        (Clock.GetUtcNow() - started).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(16));
        var claims = CashBridge.Requests.Where(request => request.Path.EndsWith("claim", StringComparison.Ordinal)).ToList();
        claims.Count.ShouldBe(5);
        claims.Select(request => request.IdempotencyKey).Distinct().Count().ShouldBe(1);
    }

    // RFC 9110 allows both forms, and a proxy in front of CashBridge may choose the second one.
    [Fact]
    public async Task Claim_toldToWaitUntilADate_isRepeated()
    {
        var account = await OpenAccountAsync(100_000);
        var busy = CashBridgeStub.Problem(429, "too_many_requests");
        busy.Headers.RetryAfter = new RetryConditionHeaderValue(Clock.GetUtcNow().AddSeconds(5));
        CashBridge.OtherAnswers["claim"] = new([busy]);

        (await PassTimeAsync(Payments.ScanAsync(account, Qr, CancellationToken))).ErrorCode.ShouldBeNull();

        CashBridge.CountOf("claim").ShouldBe(2);
    }

    [Theory]
    [InlineData("/v1/operations/{0}")]
    [InlineData("/V1/Operations/{0}")]
    [InlineData("/v1/operations/{0}/")]
    [InlineData("/v1/%6Fperations/{0}")]
    public async Task Operation_addressWrittenDifferently_stillNeedsTheKey(string path)
    {
        using var client = Bank.CreateClient();
        var address = new Uri(string.Format(null, path, Guid.CreateVersion7()), UriKind.Relative);

        using var read = await client.GetAsync(address, CancellationToken);
        using var written = await client.PutAsync(address, null, CancellationToken);

        read.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        written.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task DatabaseOfThePreviousVersion_upgraded_keepsPayments()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = (await Payments.ScanAsync(account, Qr, CancellationToken)).Payment!.Id;
        await Payments.DeclineAsync(payment, CancellationToken);
        await using (var db = await OpenDbAsync())
        {
            await db.GetService<IMigrator>().MigrateAsync("InitialBank", CancellationToken);
            await db.Database.MigrateAsync(CancellationToken);
        }

        var upgraded = (await Payments.GetPaymentAsync(payment, CancellationToken))!;

        (upgraded.Status, upgraded.DeclineReason, upgraded.Amount).ShouldBe((PaymentStatus.Declined, null, 50_000));
        await Payments.SettlePendingAsync(CancellationToken);
    }

    [Fact]
    public async Task OperationId_usedForTwoAccountsAtOnce_creditsOnlyOne()
    {
        var first = await OpenAccountAsync(0);
        var second = await OpenAccountAsync(0);
        for (var round = 0; round < 10; round++)
        {
            var id = Guid.CreateVersion7();

            var results = await Task.WhenAll(CreditAsync(id, first, 100), CreditAsync(id, second, 100));

            results.ShouldBe([HttpStatusCode.OK, HttpStatusCode.Conflict], ignoreOrder: true);
        }

        ((await GetAccountAsync(first)).Balance + (await GetAccountAsync(second)).Balance).ShouldBe(1_000);
    }

    [Fact]
    public async Task Credit_overTheLargestBalance_isAnsweredAndChangesNothing()
    {
        var account = await OpenAccountAsync(100);

        var status = await CreditAsync(Guid.CreateVersion7(), account, long.MaxValue);

        // Any answer outside the protocol would make CashBridge repeat the operation without end.
        status.ShouldBe(HttpStatusCode.OK);
        (await GetAccountAsync(account)).Balance.ShouldBe(100);
    }

    [Fact]
    public async Task Database_disconnectedDuringCapture_capturesOnceAfterRepeating()
    {
        var account = await OpenAccountAsync(100_000);
        var hold = await PlaceHoldAsync(account);
        var id = Guid.CreateVersion7();
        var body = new JsonObject
        {
            ["type"] = "capture",
            ["holdId"] = hold.ToString(),
            ["amount"] = new JsonObject { ["minorUnits"] = 50_000, ["currency"] = "PLN" },
        };
        await using (var db = await OpenDbAsync())
        {
            // The account is locked by someone else, so the capture is in the middle of its work when the connection breaks.
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken);
            await db.LockAccountAsync(account, CancellationToken);
            var interrupted = PutAsync(id, body);
            // A transaction sees the same activity all the time, so another connection looks for the waiting one.
            await using var observer = await OpenDbAsync();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var broken = 0;
            while (broken == 0)
            {
                broken = await observer.Database.SqlQuery<int>(
                    $"""
                    SELECT count(pg_terminate_backend(pid))::int AS "Value" FROM pg_stat_activity
                    WHERE datname = current_database() AND wait_event_type = 'Lock'
                    """).SingleAsync(limit.Token);
            }

            (await interrupted).ShouldNotBe(HttpStatusCode.OK);
        }

        (await GetAccountAsync(account)).Balance.ShouldBe(100_000);
        (await PutAsync(id, body)).ShouldBe(HttpStatusCode.OK);
        (await PutAsync(id, body)).ShouldBe(HttpStatusCode.OK);
        (await GetAccountAsync(account)).Balance.ShouldBe(50_000);
    }

    [Theory]
    [InlineData("operatorName")]
    [InlineData("deviceAddress")]
    [InlineData("transactionId")]
    public async Task SessionWithoutConsentData_claimed_isRefusedWithoutError(string missing)
    {
        // The customer must see who pays out and where, otherwise a forwarded code cannot be recognised.
        var account = await OpenAccountAsync(100_000);
        CashBridge.ChangeClaimed = session => session.Remove(missing);

        var outcome = await Payments.ScanAsync(account, Qr, CancellationToken);

        outcome.Payment.ShouldBeNull();
        outcome.ErrorCode.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task DepositSession_scanned_neverHoldsFunds()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.ChangeClaimed = session => session["operationType"] = "Deposit";

        var outcome = await Payments.ScanAsync(account, Qr, CancellationToken);
        if (outcome.Payment is { } payment)
        {
            await Payments.ApproveAsync(payment.Id, Pin, CancellationToken);
        }

        (await GetAccountAsync(account)).Holds.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Declined", true)]
    [InlineData("Cancelled", true)]
    [InlineData("Expired", true)]
    [InlineData("AwaitingAuthorization", false)]
    [InlineData("Authorized", false)]
    [InlineData("Dispensing", false)]
    [InlineData("DispenseUnknown", false)]
    [InlineData("Capturing", false)]
    [InlineData("Reversing", false)]
    [InlineData("Reversed", false)]
    [InlineData("ReconciliationRequired", false)]
    [InlineData("SettledManually", false)]
    [InlineData("SomethingNew", false)]
    public async Task ConsentNotAccepted_stateChecked_freesFundsOnlyWhenNothingWillBePaidOut(string state, bool released)
    {
        var account = await OpenAccountAsync(100_000);
        var payment = (await Payments.ScanAsync(account, Qr, CancellationToken)).Payment!;
        CashBridge.RefuseConsentIn = state;

        await Payments.ApproveAsync(payment.Id, Pin, CancellationToken);

        (await GetAccountAsync(account)).Holds.Count.ShouldBe(released ? 0 : 1);
    }

    private async Task<Guid> PlaceHoldAsync(Guid account)
    {
        var payment = (await Payments.ScanAsync(account, Qr, CancellationToken)).Payment!;
        await Payments.ApproveAsync(payment.Id, Pin, CancellationToken);

        return (await GetAccountAsync(account)).Holds.Single().Id;
    }

    private async Task<PaymentOutcome> PassTimeAsync(Task<PaymentOutcome> work)
    {
        while (!work.IsCompleted)
        {
            Clock.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(5, CancellationToken);
        }

        return await work;
    }

    private Task<HttpStatusCode> CreditAsync(Guid id, Guid account, long amount) => PutAsync(id, new JsonObject
    {
        ["type"] = "credit",
        ["accountId"] = account.ToString(),
        ["amount"] = new JsonObject { ["minorUnits"] = amount, ["currency"] = "PLN" },
    });

    private async Task<HttpStatusCode> PutAsync(Guid id, JsonObject body)
    {
        using var client = Bank.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        try
        {
            using var response = await client.PutAsync(new Uri($"/v1/operations/{id}", UriKind.Relative), content, CancellationToken);

            return response.StatusCode;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The test server passes an unhandled exception on. A real client would see status 500.
            return HttpStatusCode.InternalServerError;
        }
    }
}
