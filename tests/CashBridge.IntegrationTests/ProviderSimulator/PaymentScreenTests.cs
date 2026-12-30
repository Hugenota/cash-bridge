extern alias ProviderSimulator;

using System.Globalization;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProviderSimulator::CashBridge.Simulators.Provider.Bank;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;

namespace CashBridge.IntegrationTests.ProviderSimulator;

public sealed class PaymentScreenTests(PostgresFixture postgres) : BankScreenTest(postgres)
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(3);

    // Whoever got a photo of the code can notice that the ATM is somewhere else.
    [Theory]
    [InlineData("en", "Confirm only if you are standing at this ATM. A code sent by someone else is a scam.", "500.00\u00a0z\u0142")]
    [InlineData("pl", "Potwierd\u017a tylko, je\u015bli stoisz przy tym bankomacie. Kod od innej osoby to pr\u00f3ba oszustwa.", "500,00\u00a0z\u0142")]
    public async Task Consent_asked_showsAmountPlaceOperatorAndWarning(string language, string warning, string amount)
    {
        await OpenPaymentAsync(language: language);

        See(amount);
        See("1 Test Street");
        See("Demo Operator");
        See("Test account");
        See("2:00");
        TextOf("[role=note]:not(aside *) p").ShouldBe(warning);
    }

    [Fact]
    public async Task Pin_asked_repeatsWhatIsConfirmed()
    {
        await OpenPaymentAsync("?step=pin");

        See("Enter your PIN to withdraw");
        See("500.00\u00a0z\u0142");
        See("1 Test Street");
        See("Demo Operator");
        See("Demo PIN: 1234");
        See("Time left: 2:00");
        Screen.Find("header a.back-link").GetAttribute("href")!.ShouldNotContain("step=pin");
    }

    [Fact]
    public async Task IncompletePin_entered_cannotBeSent()
    {
        await OpenPaymentAsync("?step=pin");
        SeeHeading("Enter your PIN to withdraw 500.00\u00a0z\u0142");

        Screen.Find("button[type=submit]").HasAttribute("disabled").ShouldBeTrue();
        await EnterPinAsync("12");

        See("Enter your PIN");
        (await OpenDbAsync()).Accounts.Single(account => account.Id == Account).FailedPins.ShouldBe(0);
    }

    [Fact]
    public async Task WrongPin_entered_countsDownAttemptsAndThenLocks()
    {
        await OpenPaymentAsync("?step=pin");
        SeeHeading("Enter your PIN to withdraw 500.00\u00a0z\u0142");

        await EnterPinAsync("0000");
        See("Wrong PIN. 2 attempts left.");
        await EnterPinAsync("0000");
        See("Wrong PIN. 1 attempt left.");
        await EnterPinAsync("0000");

        See("Your PIN is locked for another 5:00. Nothing was taken. When it unlocks, start again at the ATM.");
        Screen.FindAll("main form").ShouldBeEmpty();
        TextOf("main").ShouldNotContain("Time left");
        Screen.FindAll("main button").Select(button => button.TextContent.Trim()).ShouldBe(["Decline"]);
    }

    [Fact]
    public async Task GoodPin_entered_asksToTakeCashAndNeverSaysPaidOutTooEarly()
    {
        await OpenPaymentAsync("?step=pin");
        SeeHeading("Enter your PIN to withdraw 500.00\u00a0z\u0142");

        await EnterPinAsync(Pin);

        SeeHeading("Take your cash from the ATM");
        Path.ShouldNotContain("step=pin");
        Screen.Markup.ShouldNotContain("paid out");
        Screen.Markup.ShouldNotContain("do not try again");
        Screen.Markup.ShouldNotContain("Transaction number");

        Wait(TimeSpan.FromMinutes(2) + Refresh);
        await SeeLaterAsync("If the ATM did not pay out, do not try again. We are checking the result and the amount stays on hold.");
        See($"Transaction number: {CashBridge.TransactionId}");
    }

    [Fact]
    public async Task CashTaken_reported_showsPaidAmount()
    {
        var payment = await OpenApprovedAsync();
        await CaptureAsync(payment, 50_000);

        Wait(Refresh);

        await SeeLaterAsync("Cash paid out");
        See("The amount was taken from your account.");
        See(CashBridge.TransactionId);
        // The ATM shows only this part, so the customer can compare both.
        TextOf(".number strong").ShouldBe(CashBridge.TransactionId[..13]);
    }

    [Fact]
    public async Task PartOfCashTaken_reported_showsBothAmounts()
    {
        var payment = await OpenApprovedAsync();
        await CaptureAsync(payment, 30_000);

        Wait(Refresh);

        await SeeLaterAsync("Part of the amount paid out");
        See("300.00\u00a0z\u0142");
        See("The ATM did not pay the other 200.00\u00a0z\u0142. It is available again.");
    }

    [Fact]
    public async Task NoCashTaken_reported_showsThatFundsAreFree()
    {
        var payment = await OpenApprovedAsync();
        await using (var db = await OpenDbAsync())
        {
            await db.Holds.Where(hold => hold.Id == payment)
                .ExecuteUpdateAsync(set => set.SetProperty(hold => hold.Status, HoldStatus.Released), CancellationToken);
        }

        Wait(Refresh);

        await SeeLaterAsync("No cash was paid out");
        See("Nothing was taken. 500.00\u00a0z\u0142 is available on your account again.");
    }

    [Fact]
    public async Task Consent_withoutAnswer_isShownAsWaitingAndNeverAsFailure()
    {
        CashBridge.LostAnswers["authorize"] = 1_000;
        CashBridge.RefuseConsentIn = "AwaitingAuthorization";
        await OpenPaymentAsync("?step=pin");
        SeeHeading("Enter your PIN to withdraw 500.00\u00a0z\u0142");

        await EnterPinAsync(Pin);

        SeeHeading("Confirming the withdrawal");
        See("Do not scan the code again.");
        Screen.Markup.ShouldNotContain("longer than usual");

        Wait(TimeSpan.FromSeconds(33));
        await SeeLaterAsync("This is taking longer than usual. You can close the app, the result will be in your history.");
        See($"Transaction number: {CashBridge.TransactionId}");
    }

    [Fact]
    public async Task TooLittleFunds_confirmed_isDeclinedWithAdvice()
    {
        CashBridge.Amount = 100_001;
        await OpenPaymentAsync("?step=pin");
        See("Enter your PIN");

        await EnterPinAsync(Pin);

        SeeHeading("Not enough funds");
        See("Choose a lower amount at the ATM and scan the new code.");
    }

    [Fact]
    public async Task OtherCurrency_confirmed_isDeclinedWithAdvice()
    {
        CashBridge.Currency = "EUR";
        await OpenPaymentAsync("?step=pin");
        See("Enter your PIN");

        await EnterPinAsync(Pin);

        SeeHeading("Different account currency");
        See("This account uses a different currency. Start again with the right account.");
    }

    [Fact]
    public async Task Consent_declined_returnsToAccountAndIsRemembered()
    {
        await OpenPaymentAsync();
        See("2:00");

        await PressAsync("Decline");

        See("Declined by you");
        Path.ShouldBe($"/?account={Account}");
        CashBridge.Status.ShouldBe("Declined");
    }

    [Fact]
    public async Task Consent_closedInAnotherWindow_isExplained()
    {
        var payment = await OpenPaymentAsync();
        See("2:00");
        await Payments.DeclineAsync(payment, CancellationToken);

        await PressAsync("Decline");

        See("This withdrawal is already closed.");
        SeeHeading("Declined by you");
    }

    [Theory]
    [InlineData("")]
    [InlineData("?step=pin")]
    public async Task TimeForConsent_ended_isExplainedWithoutButtonsToConfirm(string step)
    {
        await OpenPaymentAsync(step);
        See("1 Test Street");

        Wait(TimeSpan.FromMinutes(2));

        await SeeLaterAsync("Time is up");
        See("The time to confirm has passed. Nothing was taken. Start again at the ATM.");
        Screen.FindAll("main form, main button").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("", "en", "Withdrawal cancelled", "The withdrawal was cancelled at the ATM. Nothing was taken from your account.")]
    [InlineData("?step=pin", "en", "Withdrawal cancelled", "The withdrawal was cancelled at the ATM. Nothing was taken from your account.")]
    [InlineData("", "pl", "Wyp\u0142ata anulowana", "Wyp\u0142at\u0119 anulowano na bankomacie. Nic nie pobrano z rachunku.")]
    public async Task Withdrawal_cancelledAtTheAtm_isExplainedWithoutButtonsToConfirm(string step, string language, string heading, string text)
    {
        await OpenPaymentAsync(step, language);
        // The test clock runs the timers in the language of the test and not of the page.
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        See("1 Test Street");
        CashBridge.Status = "Cancelled";

        await SeeLaterAsync(heading);

        See(text);
        Screen.FindAll("main form, main button").ShouldBeEmpty();
        // The screen changed on its own, so the element that had the focus is gone.
        Screen.WaitForAssertion(() => FocusedElements.ShouldNotBeEmpty());
    }

    [Fact]
    public async Task Decline_pressedAfterCancellation_showsTheCancellation()
    {
        var payment = await OpenPaymentAsync();
        See("2:00");
        await CancelInDatabaseAsync(payment);

        await PressAsync("Decline");

        SeeHeading("Withdrawal cancelled");
        TextOf("main").ShouldNotContain("already closed");
    }

    [Fact]
    public async Task PinBeingChecked_withdrawalCancelled_theAnswerToThePinDecides()
    {
        var payment = await OpenPaymentAsync("?step=pin");
        See("Enter your PIN");
        await using (var db = await OpenDbAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken);
            await db.LockAccountAsync(Account, CancellationToken);
            _ = EnterPinAsync(Pin);
            await CancelInDatabaseAsync(payment);
            Wait(Refresh);
            await Task.Delay(500, CancellationToken);
            TextOf("h1").ShouldStartWith("Enter your PIN");
        }

        SeeHeading("Withdrawal cancelled");
        TextOf("main").ShouldNotContain("already closed");
    }

    [Fact]
    public async Task Screen_leftWhileConfirming_doesNotPullCustomerBack()
    {
        var payment = await OpenPaymentAsync("?step=pin");
        See("Enter your PIN");
        await using (var db = await OpenDbAsync())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken);
            await db.LockAccountAsync(Account, CancellationToken);
            _ = EnterPinAsync(Pin);
            await GoAsync($"/?account={Account}");
        }

        await EventuallyAsync(() => CashBridge.Status == "Authorized");
        await EventuallyAsync(() =>
            Payments.GetPaymentAsync(payment, CancellationToken).GetAwaiter().GetResult()!.Status == PaymentStatus.Approved);
        await Task.Delay(300, CancellationToken);
        Path.ShouldBe($"/?account={Account}");
    }

    [Fact]
    public void UnknownPayment_opened_isNotFound()
    {
        Open($"/payments/{Guid.CreateVersion7()}");

        SeeHeading("Page not found");
    }

    private async Task CancelInDatabaseAsync(Guid id)
    {
        await using var db = await OpenDbAsync();
        (await db.Payments.SingleAsync(payment => payment.Id == id, CancellationToken)).Cancel();
        await db.SaveChangesAsync(CancellationToken);
    }

    private async Task<Guid> OpenPaymentAsync(string query = "", string language = "en")
    {
        var payment = (await Payments.ScanAsync(Account, Qr, CancellationToken)).Payment!.Id;
        Open($"/payments/{payment}{query}", language);

        return payment;
    }

    /// <summary>Returns the hold.</summary>
    private async Task<Guid> OpenApprovedAsync()
    {
        var payment = await OpenPaymentAsync();
        await Payments.ApproveAsync(payment, Pin, CancellationToken);
        Wait(Refresh);
        await SeeLaterAsync("Take your cash from the ATM");

        return (await GetAccountAsync(Account)).Holds.Single().Id;
    }

    private Task<Operation?> CaptureAsync(Guid hold, long amount) => Bank.Services.GetRequiredService<OperationProcessor>()
        .ProcessAsync(Guid.CreateVersion7(), new OperationOrder("capture", hold.ToString(), amount, "PLN"), CancellationToken);
}
