using Bunit;
using Microsoft.AspNetCore.Components;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class TransactionDetailsTests : TransactionScreenTest
{
    private IEnumerable<string> History => Screen.FindAll(".rz-timeline-item").Select(TextOf);

    [Fact]
    public void Withdrawal_withoutReport_showsWhereTheMoneyIsAndWhatHappened()
    {
        Add(First, "DispenseUnknown",
            Event("authorized", "Authorized", "client:demo-bank", "12:00:18"),
            Event("dispensing_started", "Dispensing", $"device:{Atm}", "12:00:19"),
            Event("report_missing", "DispenseUnknown", "system", "12:01:49"));

        Open($"/transactions/{First}");

        See("The amount stays on hold until we know how much it paid out.");
        See("On hold at the bank 500.00\u00a0z\u0142 Paid out by the ATM unknown Taken from the account 0.00\u00a0z\u0142");
        Screen.WaitForAssertion(() => History.ShouldBe(
        [
            "Dispense result unknown 12:01:49 UTC \u00b7 system",
            "Dispensing cash 12:00:19 UTC \u00b7 ATM",
            "Authorized 12:00:18 UTC \u00b7 Demo Bank",
            "Awaiting authorization 12:00:03 UTC \u00b7 Demo Bank",
        ]));
        See($"Operator Demo operator Bank Demo Bank Full number {First}");
    }

    [Fact]
    public void Events_withMoreData_showThem()
    {
        Add(First, "ReconciliationRequired",
            Event("dispensed", "Capturing", $"device:{Atm}", "12:00:25", 30_000),
            Event("provider_rejected", "ReconciliationRequired", "system", "12:00:26", reason: "hold_not_found"),
            Event("decided_dispensed", "Capturing", "staff:7", "12:03:00"),
            Event("<b>new_event</b>", "Capturing", "<i>somebody</i>", "12:04:00"));

        Open($"/transactions/{First}");

        See("A person will decide.");
        Screen.WaitForAssertion(() => History.Take(4).ShouldBe(
        [
            "<b>new_event</b> 12:04:00 UTC \u00b7 <i>somebody</i>",
            "Decision: cash was paid out 12:03:00 UTC \u00b7 employee",
            "Refused by the bank 12:00:26 UTC \u00b7 system: hold_not_found",
            "Result from the ATM 12:00:25 UTC \u00b7 ATM \u00b7 300.00\u00a0z\u0142",
        ]));
    }

    // The bank can send any text, and the API passes it on unchanged.
    [Fact]
    public void ReferenceFromBank_withMarkup_isShownAsPlainText()
    {
        const string Reference = "<img src=x onerror=alert(1)><b>hold</b>&amp;";
        Add(First, "Authorized")["holdReference"] = Reference;

        Open($"/transactions/{First}");

        Screen.WaitForAssertion(() => Screen.FindAll(".panel dd").Select(value => value.TextContent).ShouldContain(Reference));
        Screen.FindAll(".panel img").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(3, "The bank is not responding. Next attempt at 12:05:30 UTC.")]
    public void BankSilent_afterThreeAttempts_isExplained(int attempts, string? expected)
    {
        var row = Add(First, "Capturing");
        (row["providerAttempts"], row["nextProviderAttemptAt"]) = (attempts, "2026-12-30T12:05:30Z");

        Open($"/transactions/{First}");

        See("Where the money is");
        (Screen.FindAll(".panel .notice").Count == 0 ? null : TextOf(".panel .notice p").Replace("UTC.", "UTC.", StringComparison.Ordinal)).ShouldBe(expected);
    }

    [Fact]
    public void NotesTakenBack_shown_haveTheirOwnLine()
    {
        Add(First, "ReconciliationRequired")["retractedAmount"] = Money(50_000);

        Open($"/transactions/{First}");

        See("Taken back by the ATM 500.00\u00a0z\u0142");
    }

    [Fact]
    public async Task Row_opened_keepsTheFilterAndMovesTheFocus()
    {
        Add(First, "Completed");
        Add(Second, "Completed");
        Open("/transactions?state=completed");
        See("019b6a4b-90d4");

        await GoAsync(Screen.FindAll(".cell-number a")[1].GetAttribute("href")!);

        Screen.WaitForAssertion(() => TextOf(".panel h2").ShouldBe("019b6a4b-90d4"));
        Path.ShouldBe($"/transactions/{Second}?state=completed");
        Screen.Find("tr[aria-selected=true]").TextContent.ShouldContain("019b6a4b-90d4");
        var heading = LastFocused();

        await Screen.Find("section.panel").KeyDownAsync(Key.Escape);

        Path.ShouldBe("/transactions?state=completed");
        Screen.WaitForAssertion(() => Screen.FindAll(".panel").ShouldBeEmpty());
        Screen.WaitForAssertion(() => LastFocused().ShouldNotBe(heading));
    }

    [Fact]
    public async Task Row_clickedAnywhere_opensTheTransaction()
    {
        Add(First, "Completed");
        Open("/transactions");
        See("019b6a4f-7c21");

        await Screen.Find("tr.rz-data-row").ClickAsync();

        Path.ShouldBe($"/transactions/{First}");
    }

    [Fact]
    public async Task AnotherRow_opened_replacesTheTransaction()
    {
        Add(First, "Completed");
        Add(Second, "Declined");
        Open($"/transactions/{First}");
        Screen.WaitForAssertion(() => TextOf(".panel").ShouldContain("Completed"));

        await GoAsync($"/transactions/{Second}");

        Screen.WaitForAssertion(() => TextOf(".panel").ShouldContain("Declined"));
        TextOf(".panel").ShouldNotContain("Completed");
    }

    [Fact]
    public async Task UnknownNumber_inTheAddress_leadsToTheList()
    {
        Open($"/transactions/{First}");
        See("No such transaction");

        await PressAsync("Back to the list");

        Path.ShouldBe("/transactions");
    }

    [Fact]
    public async Task Number_copied_isConfirmed()
    {
        Add(First, "Completed");
        Open($"/transactions/{First}");
        See("Where the money is");

        await PressAsync("Copy the full number");

        JavaScript.Invocations["navigator.clipboard.writeText"].ShouldHaveSingleItem().Arguments.ShouldBe([First]);
        TextOf(".copied").ShouldBe("Copied");
    }

    [Fact]
    public void Transaction_leftOpen_refreshesItself()
    {
        var row = Add(First, "Dispensing");
        Open($"/transactions/{First}");
        Screen.WaitForAssertion(() => TextOf(".panel").ShouldContain("Paid out by the ATM in progress"));
        (row["status"], row["dispensedAmount"]) = ("Completed", Money(50_000));

        WaitTenSeconds();

        Screen.WaitForAssertion(() => TextOf(".panel").ShouldContain("Paid out by the ATM 500.00"));
    }

    [Fact]
    public void Api_down_isSaidBeforeAndAfterTheFirstAnswer()
    {
        Add(First, "Completed");
        IsDown = true;
        Open($"/transactions/{First}");
        See("The transaction could not be loaded");

        IsDown = false;
        WaitTenSeconds();
        Screen.WaitForAssertion(() => TextOf(".panel").ShouldContain("Where the money is"));

        IsDown = true;
        WaitTenSeconds();
        Screen.WaitForAssertion(() => TextOf(".panel").ShouldContain("This is the state from"));
        TextOf(".panel").ShouldContain("Where the money is");
    }

    private string LastFocused() =>
        ((ElementReference)JavaScript.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0]!).Id;
}
