extern alias ProviderSimulator;

using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProviderSimulator::CashBridge.Simulators.Provider.Bank;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;
using ProviderSimulator::CashBridge.Simulators.Provider.Platform;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>The customer's side: scan, consent, and what CashBridge is told.</summary>
public sealed class PaymentTests(PostgresFixture postgres) : BankTest(postgres)
{
    private static readonly string Qr = QrPrefix + CashBridgeStub.Token;

    [Fact]
    public async Task Qr_scanned_showsAmountOperatorAndAddressWithoutHoldingFunds()
    {
        var account = await OpenAccountAsync(100_000);

        var payment = (await Payments.ScanAsync(account, Qr, CancellationToken)).Payment!;

        payment.Status.ShouldBe(PaymentStatus.AwaitingConsent);
        (payment.Amount, payment.Currency).ShouldBe((50_000, "PLN"));
        (payment.OperatorName, payment.DeviceAddress).ShouldBe(("Demo Operator", "1 Test Street"));
        payment.TransactionId.ToString().ShouldBe(CashBridge.TransactionId);
        (await GetAccountAsync(account)).Available.ShouldBe(100_000);
    }

    [Fact]
    public async Task ForeignQr_scanned_isRefusedWithoutCallingAnyone()
    {
        var account = await OpenAccountAsync(100_000);

        var outcome = await Payments.ScanAsync(account, "https://evil.example/s#" + CashBridgeStub.Token, CancellationToken);

        outcome.ErrorCode.ShouldBe("qr_invalid");
        CashBridge.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ClaimAnswer_lost_isRepeatedWithTheSameKey()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.LostAnswers["claim"] = 1;

        var outcome = await Payments.ScanAsync(account, Qr, CancellationToken);

        outcome.ErrorCode.ShouldBeNull();
        CashBridge.Requests.Where(request => request.Path.EndsWith("claim", StringComparison.Ordinal))
            .Select(request => request.IdempotencyKey).Distinct().Count().ShouldBe(1);
    }

    [Theory]
    [InlineData(409, "idempotency_request_in_progress")]
    [InlineData(429, "too_many_requests")]
    public async Task Claim_toldToWait_isRepeatedWithTheSameKeyAfterThatTime(int status, string code)
    {
        var account = await OpenAccountAsync(100_000);
        List<DateTimeOffset> claimedAt = [];
        CashBridge.ChangeClaimed = _ =>
        {
            claimedAt.Add(Clock.GetUtcNow());
            CashBridge.OtherAnswers["claim"] = new([CashBridgeStub.Problem(status, code, 7)]);
        };
        CashBridge.LostAnswers["claim"] = 1;

        var outcome = await PassTimeAsync(Payments.ScanAsync(account, Qr, CancellationToken));

        outcome.ErrorCode.ShouldBeNull();
        (claimedAt[1] - claimedAt[0]).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(7));
        CashBridge.Requests.Where(request => request.Path.EndsWith("claim", StringComparison.Ordinal))
            .Select(request => request.IdempotencyKey).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task Claim_toldToWaitTooLong_doesNotKeepTheCustomerWaiting()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.OtherAnswers["claim"] = new([CashBridgeStub.Problem(429, "too_many_requests", 60)]);

        (await Payments.ScanAsync(account, Qr, CancellationToken)).ErrorCode.ShouldBe("cashbridge_unavailable");

        CashBridge.CountOf("claim").ShouldBe(1);
    }

    [Fact]
    public async Task Claim_toldToWaitAgainAndAgain_givesUp()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.OtherAnswers["claim"] = new(
            Enumerable.Range(0, 100).Select(_ => CashBridgeStub.Problem(409, "idempotency_request_in_progress", 0)));

        (await PassTimeAsync(Payments.ScanAsync(account, Qr, CancellationToken))).ErrorCode.ShouldBe("cashbridge_unavailable");
    }

    [Fact]
    public async Task TooManyWrongCodes_scanned_showsTheReasonAtOnce()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.OtherAnswers["claim"] = new([CashBridgeStub.Problem(429, "too_many_failed_claims", 5)]);

        (await Payments.ScanAsync(account, Qr, CancellationToken)).ErrorCode.ShouldBe("too_many_failed_claims");
    }

    [Theory]
    [InlineData("operatorName", " ")]
    [InlineData("operatorName", null)]
    [InlineData("deviceAddress", "")]
    [InlineData("expiresAt", "0001-01-01T00:00:00Z")]
    public async Task IncompleteSession_claimed_isRefusedAndNotClaimedAgain(string field, string? value)
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.ChangeClaimed = session => session[field] = value;

        (await Payments.ScanAsync(account, Qr, CancellationToken)).ErrorCode.ShouldBe("session_not_supported");

        CashBridge.CountOf("claim").ShouldBe(1);
    }

    [Fact]
    public async Task TooLongOperatorName_claimed_isRefusedWithoutError()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.ChangeClaimed = session => session["operatorName"] = new string('x', 201);

        (await Payments.ScanAsync(account, Qr, CancellationToken)).ErrorCode.ShouldBe("session_not_supported");
    }

    [Fact]
    public async Task UsedQr_scanned_returnsTheReasonFromCashBridge()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.Status = "Completed";

        (await Payments.ScanAsync(account, Qr, CancellationToken)).ErrorCode.ShouldBe("session_expired");
    }

    [Fact]
    public async Task Consent_given_holdsFundsAndSendsTheHold()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);

        var approved = (await Payments.ApproveAsync(payment, Pin, CancellationToken)).Payment!;

        approved.Status.ShouldBe(PaymentStatus.Approved);
        var view = await GetAccountAsync(account);
        (view.Balance, view.Available).ShouldBe((100_000, 50_000));
        var body = CashBridge.Requests.Single(request => request.Path.EndsWith("authorize", StringComparison.Ordinal)).Body!;
        ((string?)body["holdReference"]).ShouldBe(view.Holds.ShouldHaveSingleItem().Id.ToString());
        ((long?)body["amount"]!["minorUnits"]).ShouldBe(50_000);
    }

    [Fact]
    public async Task CustomerReference_sent_isOpaqueAndStable()
    {
        var account = await OpenAccountAsync(100_000);
        await ScanAsync(account);

        var reference = (string?)CashBridge.Requests.Single(request => request.Path.EndsWith("claim", StringComparison.Ordinal)).Body!["customerRef"];

        reference.ShouldNotBeNullOrWhiteSpace();
        reference.ShouldNotContain(account.ToString());
        reference.ShouldNotContain("Test account");
    }

    [Fact]
    public async Task ConsentGivenTwice_atTheSameTime_holdsFundsOnce()
    {
        var account = await OpenAccountAsync(200_000);
        var payment = await ScanAsync(account);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Payments.ApproveAsync(payment, Pin, CancellationToken)));

        (await GetAccountAsync(account)).Available.ShouldBe(150_000);
    }

    [Fact]
    public async Task FundsMissing_approved_declinesAtCashBridge()
    {
        var account = await OpenAccountAsync(49_999);
        var payment = await ScanAsync(account);

        var outcome = await Payments.ApproveAsync(payment, Pin, CancellationToken);

        outcome.ErrorCode.ShouldBe("insufficient_funds");
        (await GetStoredAsync(payment)).DeclineReason.ShouldBe(DeclineReason.InsufficientFunds);
        CashBridge.Status.ShouldBe("Declined");
        (await GetAccountAsync(account)).Holds.ShouldBeEmpty();
    }

    [Fact]
    public async Task OtherCurrency_approved_isNotConverted()
    {
        var account = await OpenAccountAsync(100_000, "EUR");
        var payment = await ScanAsync(account);

        (await Payments.ApproveAsync(payment, Pin, CancellationToken)).ErrorCode.ShouldBe("currency_mismatch");
        (await GetStoredAsync(payment)).DeclineReason.ShouldBe(DeclineReason.CurrencyMismatch);

        CashBridge.Status.ShouldBe("Declined");
    }

    [Fact]
    public async Task WrongPin_repeated_blocksEvenTheRightOneForAWhile()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);

        var unlockedAt = Clock.GetUtcNow().AddMinutes(5);
        (await TryPinAsync("0000")).ShouldBe(("wrong_pin", 2, null));
        (await TryPinAsync("0000")).ShouldBe(("wrong_pin", 1, null));
        (await TryPinAsync("0000")).ShouldBe(("wrong_pin", 0, unlockedAt));

        (await TryPinAsync(Pin)).ShouldBe(("pin_locked", 0, unlockedAt));
        (await GetAccountAsync(account)).Holds.ShouldBeEmpty();
        Clock.Advance(TimeSpan.FromMinutes(5));
        (await Payments.ApproveAsync(payment, Pin, CancellationToken)).ErrorCode.ShouldBe("session_expired", "the PIN works again");

        async Task<(string?, int?, DateTimeOffset?)> TryPinAsync(string pin)
        {
            var outcome = await Payments.ApproveAsync(payment, pin, CancellationToken);

            return (outcome.ErrorCode, outcome.PinAttemptsLeft, outcome.PinLockedUntil);
        }
    }

    [Fact]
    public async Task WrongPin_afterTheLockEnds_countsFromTheStart()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        for (var i = 0; i < 3; i++)
        {
            await Payments.ApproveAsync(payment, "0000", CancellationToken);
        }

        Clock.Advance(TimeSpan.FromMinutes(5));
        var outcome = await Payments.ApproveAsync(payment, "0000", CancellationToken);

        (outcome.ErrorCode, outcome.PinAttemptsLeft, outcome.PinLockedUntil).ShouldBe(("wrong_pin", 2, null));
    }

    [Fact]
    public async Task WrongPins_atTheSameTime_areAllCounted()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => Payments.ApproveAsync(payment, "0000", CancellationToken)));

        outcomes.Count(outcome => outcome.ErrorCode == "wrong_pin").ShouldBe(3);
        outcomes.Count(outcome => outcome.ErrorCode == "pin_locked").ShouldBe(7);
    }

    [Theory]
    [InlineData(119, null)]
    [InlineData(120, "session_expired")]
    public async Task Consent_nearTheEndOfTheSession_respectsTheLimit(int seconds, string? error)
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);

        Clock.Advance(TimeSpan.FromSeconds(seconds));

        (await Payments.ApproveAsync(payment, Pin, CancellationToken)).ErrorCode.ShouldBe(error);
    }

    [Fact]
    public async Task Customer_declines_tellsCashBridgeAndHoldsNothing()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);

        (await Payments.DeclineAsync(payment, CancellationToken)).Payment!.Status.ShouldBe(PaymentStatus.Declined);
        (await GetStoredAsync(payment)).DeclineReason.ShouldBe(DeclineReason.Customer);

        CashBridge.Status.ShouldBe("Declined");
        (await Payments.ApproveAsync(payment, Pin, CancellationToken)).ErrorCode.ShouldBe("payment_closed");
        (await GetAccountAsync(account)).Holds.ShouldBeEmpty();
    }

    [Fact]
    public async Task CashBridge_refusesLateConsent_releasesTheHold()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.Status = "Expired";

        var outcome = await Payments.ApproveAsync(payment, Pin, CancellationToken);

        outcome.Payment!.Status.ShouldBe(PaymentStatus.Refused);
        var view = await GetAccountAsync(account);
        view.Available.ShouldBe(100_000);
        view.Holds.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConsentAnswer_lost_keepsTheHoldAndIsSettledByCheckingTheState()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.LostAnswers["authorize"] = 1;

        var outcome = await Payments.ApproveAsync(payment, Pin, CancellationToken);

        outcome.Payment!.Status.ShouldBe(PaymentStatus.Approved);
        (await GetAccountAsync(account)).Holds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CashBridge_unreachable_keepsTheHoldAndSendsTheSameConsentLater()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.LostAnswers["authorize"] = 1;
        CashBridge.LostAnswers[CashBridge.TransactionId] = 1;

        var outcome = await Payments.ApproveAsync(payment, Pin, CancellationToken);
        outcome.Payment!.Status.ShouldBe(PaymentStatus.Authorizing);
        (await GetAccountAsync(account)).Available.ShouldBe(50_000);

        await Payments.SettlePendingAsync(CancellationToken);

        (await Payments.GetPaymentAsync(payment, CancellationToken))!.Status.ShouldBe(PaymentStatus.Approved);
        CashBridge.Requests.Where(request => request.Path.EndsWith("authorize", StringComparison.Ordinal))
            .Select(request => request.IdempotencyKey).Distinct().Count().ShouldBe(1);
        (await GetAccountAsync(account)).Holds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ManyConsentsWithoutAnswer_repeated_doNotBlockNewerOnes()
    {
        var account = await OpenAccountAsync(2_000_000);
        await using (var db = await OpenDbAsync())
        {
            var owner = await db.Accounts.SingleAsync(row => row.Id == account, CancellationToken);
            for (var i = 0; i < 20; i++)
            {
                var stuck = Payment.Scanned(
                    account, Guid.CreateVersion7(), 100, "PLN", "Operator", "Address", Clock.GetUtcNow().AddMinutes(1), Clock.GetUtcNow());
                stuck.Authorize(Hold.Place(owner, 100, Clock.GetUtcNow()));
                db.Add(stuck);
            }

            await db.SaveChangesAsync(CancellationToken);
        }

        Clock.Advance(TimeSpan.FromSeconds(1));
        var payment = await ScanAsync(account);
        CashBridge.LostAnswers["authorize"] = 1;
        CashBridge.LostAnswers[CashBridge.TransactionId] = 1;
        await Payments.ApproveAsync(payment, Pin, CancellationToken);

        Clock.Advance(TimeSpan.FromSeconds(1));
        await Payments.SettlePendingAsync(CancellationToken);
        await Payments.SettlePendingAsync(CancellationToken);

        (await GetStoredAsync(payment)).Status.ShouldBe(PaymentStatus.Approved);
    }

    [Fact]
    public async Task CashBridge_redirects_isNeverFollowedWithTheSecret()
    {
        await ScanAsync(await OpenAccountAsync(100_000));

        RealHandlers.Count.ShouldBe(2, "one client for tokens and one for the Partner API");
        RealHandlers.Values.ShouldAllBe(handler => handler is SocketsHttpHandler && !((SocketsHttpHandler)handler).AllowAutoRedirect);
    }

    [Fact]
    public async Task CashBridge_calledTwice_reusesTheAccessToken()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        await Payments.ApproveAsync(payment, Pin, CancellationToken);

        CashBridge.CountOf("/connect/token").ShouldBe(1);
    }

    [Fact]
    public async Task AccessToken_forgottenByCashBridge_isReplacedWithoutTheCustomerNoticing()
    {
        var account = await OpenAccountAsync(100_000);
        await Payments.ScanAsync(account, QrPrefix + new string('x', 43), CancellationToken);
        CashBridge.AccessToken = "token-after-restart";

        var outcome = await Payments.ScanAsync(account, Qr, CancellationToken);

        outcome.ErrorCode.ShouldBeNull();
        CashBridge.CountOf("/connect/token").ShouldBe(2);
    }

    [Fact]
    public async Task Consent_repeatedWithNewToken_isTheSameRequest()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.OtherAnswers["authorize"] = new([new HttpResponseMessage(HttpStatusCode.Unauthorized)]);

        (await Payments.ApproveAsync(payment, Pin, CancellationToken)).Payment!.Status.ShouldBe(PaymentStatus.Approved);

        var sent = CashBridge.Requests.Where(request => request.Path.EndsWith("authorize", StringComparison.Ordinal)).ToList();
        sent.Count.ShouldBe(2);
        sent[1].IdempotencyKey.ShouldBe(sent[0].IdempotencyKey);
        sent[1].Body!.ToJsonString().ShouldBe(sent[0].Body!.ToJsonString());
    }

    [Fact]
    public async Task AccessToken_refusedLate_doesNotDropTheNewOne()
    {
        var tokens = Bank.Services.GetRequiredService<AccessTokenSource>();
        var old = await tokens.GetAsync(CancellationToken);
        tokens.Forget(old);
        CashBridge.AccessToken = "token-after-restart";
        var renewed = await tokens.GetAsync(CancellationToken);

        tokens.Forget(old);

        (await tokens.GetAsync(CancellationToken)).ShouldBe(renewed);
        CashBridge.CountOf("/connect/token").ShouldBe(2);
    }

    [Fact]
    public async Task Request_refusedWithEveryToken_isRepeatedOnceWithTheSameKey()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.OtherAnswers["decline"] = new([Unauthorized(), Unauthorized(), Unauthorized()]);

        await Payments.DeclineAsync(payment, CancellationToken);

        var sent = CashBridge.Requests.Where(request => request.Path.EndsWith("decline", StringComparison.Ordinal)).ToList();
        sent.Count.ShouldBe(2);
        sent[1].IdempotencyKey.ShouldBe(sent[0].IdempotencyKey);

        static HttpResponseMessage Unauthorized() => new(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Withdrawal_cancelledAtTheAtm_isClosedInTheBackground()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.Status = "Cancelled";

        Clock.AdvanceAndSettle(TimeSpan.FromSeconds(5));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while ((await Payments.GetPaymentAsync(payment, limit.Token))!.Status != PaymentStatus.Cancelled)
        {
            await Task.Yield();
        }

        (await Payments.ApproveAsync(payment, Pin, CancellationToken)).ErrorCode.ShouldBe("payment_closed");
        (await GetAccountAsync(account)).Holds.ShouldBeEmpty();
        CashBridge.CountOf("authorize").ShouldBe(0);
    }

    [Theory]
    [InlineData("AwaitingAuthorization")]
    [InlineData("Expired")]
    [InlineData("SomethingNew")]
    [InlineData(null)]
    public async Task PaymentWaitingForConsent_notCancelled_staysOpen(string? status)
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.Status = status;

        await Payments.CloseCancelledAsync(CancellationToken);

        (await GetStoredAsync(payment)).Status.ShouldBe(PaymentStatus.AwaitingConsent);
    }

    [Fact]
    public async Task ManyPaymentsWaitingForConsent_cashBridgeSilent_areNotAllAsked()
    {
        var account = await OpenAccountAsync(100_000);
        await ScanAsync(account);
        Clock.Advance(TimeSpan.FromSeconds(1));
        await using (var db = await OpenDbAsync())
        {
            db.AddRange(Enumerable.Range(0, 3).Select(_ => Payment.Scanned(
                account, Guid.CreateVersion7(), 100, "PLN", "Operator", "Address", Clock.GetUtcNow().AddMinutes(1), Clock.GetUtcNow())));
            await db.SaveChangesAsync(CancellationToken);
        }

        CashBridge.LostAnswers[CashBridge.TransactionId] = 1;
        var before = CashBridge.Requests.Count;

        await Payments.CloseCancelledAsync(CancellationToken);

        // The first scanned is asked first, and its missing answer ends this round.
        (CashBridge.Requests.Count - before).ShouldBe(1);
    }

    [Fact]
    public async Task ConsentGiven_whileTheCancellationIsRead_isNotOverwritten()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.Status = "Cancelled";
        Task closing;
        await using (var db = await OpenDbAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken);
            var owner = (await db.LockAccountAsync(account, CancellationToken))!;
            closing = Payments.CloseCancelledAsync(CancellationToken);
            await Task.Delay(300, CancellationToken);
            (await db.Payments.SingleAsync(row => row.Id == payment, CancellationToken)).Authorize(Hold.Place(owner, 50_000, Clock.GetUtcNow()));
            await db.SaveChangesAsync(CancellationToken);
            await transaction.CommitAsync(CancellationToken);
        }

        await closing;

        (await GetStoredAsync(payment)).Status.ShouldBe(PaymentStatus.Authorizing);
        (await GetAccountAsync(account)).Holds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ConsentTimeOver_notAskedAbout()
    {
        await ScanAsync(await OpenAccountAsync(100_000));
        Clock.Advance(TimeSpan.FromMinutes(2));
        await Payments.CloseCancelledAsync(CancellationToken);
        var asked = CashBridge.CountOf(CashBridge.TransactionId);

        await Payments.CloseCancelledAsync(CancellationToken);

        CashBridge.CountOf(CashBridge.TransactionId).ShouldBe(asked);
    }

    [Fact]
    public async Task ConsentsForDifferentPayments_atTheSameTime_neverHoldMoreThanTheBalance()
    {
        var account = await OpenAccountAsync(100_000);
        var payments = Enumerable.Range(0, 10).Select(_ => Payment.Scanned(
            account, Guid.CreateVersion7(), 40_000, "PLN", "Operator", "Address", Clock.GetUtcNow().AddMinutes(1), Clock.GetUtcNow())).ToList();
        await using (var db = await OpenDbAsync())
        {
            db.AddRange(payments);
            await db.SaveChangesAsync(CancellationToken);
        }

        var outcomes = await Task.WhenAll(payments.Select(payment => Payments.ApproveAsync(payment.Id, Pin, CancellationToken)));

        outcomes.Count(outcome => outcome.ErrorCode is null).ShouldBe(2);
        outcomes.Count(outcome => outcome.ErrorCode == "insufficient_funds").ShouldBe(8);
        (await GetAccountAsync(account)).Available.ShouldBe(20_000);
    }

    [Fact]
    public async Task PendingConsent_timePasses_isSentAgainInTheBackground()
    {
        var account = await OpenAccountAsync(100_000);
        var payment = await ScanAsync(account);
        CashBridge.LostAnswers["authorize"] = 1;
        CashBridge.LostAnswers[CashBridge.TransactionId] = 1;
        await Payments.ApproveAsync(payment, Pin, CancellationToken);

        Clock.Advance(TimeSpan.FromSeconds(5));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while ((await Payments.GetPaymentAsync(payment, limit.Token))!.Status != PaymentStatus.Approved)
        {
            await Task.Yield();
        }
    }

    [Fact]
    public async Task WholePayment_loggedAtEveryLevel_revealsNoSecretsAndNoCustomer()
    {
        var account = await OpenAccountAsync(100_000);
        CashBridge.LostAnswers["claim"] = 1;
        CashBridge.LostAnswers["authorize"] = 1;
        await Payments.ScanAsync(account, QrPrefix + "short", CancellationToken);
        var payment = await ScanAsync(account);
        await Payments.ApproveAsync(payment, "0000", CancellationToken);
        await Payments.ApproveAsync(payment, Pin, CancellationToken);

        var customerRef = (string)CashBridge.Requests.First(request => request.Path.EndsWith("claim", StringComparison.Ordinal)).Body!["customerRef"]!;
        string[] secrets = [CashBridgeStub.Token, customerRef, CashBridgeStub.ClientSecret, "test-access-token", ApiKey];
        Logs.Messages.ShouldNotBeEmpty();
        Logs.Messages.Where(message => secrets.Any(secret => message.Contains(secret, StringComparison.Ordinal))).ShouldBeEmpty();
    }

    private async Task<PaymentView> GetStoredAsync(Guid payment) => (await Payments.GetPaymentAsync(payment, CancellationToken))!;

    private async Task<T> PassTimeAsync<T>(Task<T> work)
    {
        while (!work.IsCompleted)
        {
            Clock.Advance(TimeSpan.FromMilliseconds(500));
            await Task.Delay(5, CancellationToken);
        }

        return await work;
    }

    private async Task<Guid> ScanAsync(Guid account) => (await Payments.ScanAsync(account, Qr, CancellationToken)).Payment!.Id;
}
