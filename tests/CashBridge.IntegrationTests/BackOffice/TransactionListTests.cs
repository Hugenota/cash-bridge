using Bunit;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class TransactionListTests : TransactionScreenTest
{
    [Fact]
    public void List_opened_showsNamesInsteadOfIdentifiers()
    {
        Add(First, "DispenseUnknown");

        Open("/transactions");

        See("019b6a4f-7c21 today, 12:00:03 UTC Dispense result unknown 1 Sample Street, Warsaw Demo operator Demo Bank 500.00\u00a0z\u0142");
        See("1\u20131 of 1");
        Screen.Find(".cell-number a").GetAttribute("href").ShouldBe($"/transactions/{First}");
        ListRequest.ShouldBe("/admin/transactions?from=2026-12-29T12:04:41Z&sort=createdAt&direction=desc&page=1&pageSize=25");
    }

    [Fact]
    public void AmountPaidOut_differentFromTheOrder_isShown()
    {
        Add(First, "Completed")["dispensedAmount"] = Money(30_000);
        Add(Second, "Completed")["dispensedAmount"] = Money(50_000);

        Open("/transactions");

        See("paid out 300.00\u00a0z\u0142");
        SeeNo("paid out 500.00");
    }

    [Fact]
    public void Tiles_displayed_addUpToAll()
    {
        Open("/transactions");

        Screen.WaitForAssertion(() => Screen.FindAll(".tiles strong").Select(number => number.TextContent)
            .ShouldBe(["1,216", "3", "5", "1,203", "4"]));
    }

    [Fact]
    public async Task Tile_pressedWithoutNumbers_stillFilters()
    {
        HasNoCounts = true;
        Add(First, "DispenseUnknown");
        Open("/transactions?page=2");
        See("019b6a4f-7c21");
        Screen.FindAll(".tiles strong").ShouldAllBe(number => number.TextContent == "\u2013");

        await PressAsync("Need attention");

        Path.ShouldBe("/transactions?state=attention");
        Screen.WaitForAssertion(() => ListRequest.ShouldStartWith("/admin/transactions?status=DispenseUnknown&status=ReconciliationRequired&from="));
        Screen.WaitForAssertion(() => Screen.Find("[role=status].visually-hidden").TextContent.ShouldBe("1 transaction"));
    }

    [Fact]
    public async Task Number_typed_searchesTheWholeHistory()
    {
        Add(First, "Completed");
        Open("/transactions?period=7d");
        See("019b6a4f-7c21");

        await Screen.Find("[aria-label='Transaction number']").ChangeAsync(" 019B6A4F-7C21 ");

        Path.ShouldBe("/transactions?number=019b6a4f-7c21&period=7d");
        See("Searching the whole history");
        Screen.WaitForAssertion(() => ListRequest.ShouldStartWith("/admin/transactions?number=019b6a4f-7c21&sort"));
    }

    [Fact]
    public async Task Number_notFound_offersToClearTheFilters()
    {
        Open("/transactions?number=half");
        See("No such transaction");
        // Half of a number is refused by the API, so it is not asked.
        Requests.ShouldNotContain(path => path.Contains("half", StringComparison.Ordinal));

        await PressAsync("Clear filters");

        Path.ShouldBe("/transactions");
        See("No transactions");
    }

    [Fact]
    public void Operator_inTheAddress_meansAllItsAtms()
    {
        Open($"/transactions?operator={Operator}");

        Screen.WaitForAssertion(() => ListRequest.ShouldContain($"?deviceId={Atm}&deviceId={SecondAtm}&"));
    }

    // Without this, no ATM at all would mean every ATM.
    [Fact]
    public void Operator_withoutAtms_hasNoTransactions()
    {
        Add(First, "Completed");

        Open($"/transactions?operator={Bank}");

        See("No transactions");
        Requests.ShouldNotContain(path => path.StartsWith("/admin/transactions?", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pages_turned_changeTheAddress()
    {
        Add(First, "Completed");
        Total = 60;
        Open("/transactions?state=completed&page=2");
        See("26\u201326 of 60");

        await PressAsync("Next page");

        Path.ShouldBe("/transactions?state=completed&page=3");
        Screen.WaitForAssertion(() => Screen.Find("[aria-label='Next page']").HasAttribute("disabled").ShouldBeTrue());
    }

    [Fact]
    public void Page_emptiedInTheMeantime_leadsToTheLastOne()
    {
        Total = 30;

        Open("/transactions?page=9");

        Screen.WaitForAssertion(() => Path.ShouldBe("/transactions?page=2"));
    }

    [Fact]
    public async Task Header_clicked_sortsInTheApi()
    {
        Add(First, "Completed");
        Open("/transactions");
        See("019b6a4f-7c21");

        await Screen.FindAll("th > div").Single(header => header.TextContent.Contains("Amount", StringComparison.Ordinal)).ClickAsync();
        Screen.WaitForAssertion(() => ListRequest.ShouldContain("sort=amount&direction=desc"));
        Path.ShouldBe("/transactions?sort=amount");

        await Screen.FindAll("th > div").Single(header => header.TextContent.Contains("Amount", StringComparison.Ordinal)).ClickAsync();
        Screen.WaitForAssertion(() => ListRequest.ShouldContain("sort=amount&direction=asc"));
    }

    [Fact]
    public void FirstPage_leftOpen_refreshesItselfQuietly()
    {
        var row = Add(First, "Dispensing");
        Open("/transactions");
        See("Dispensing cash");
        row["status"] = "Capturing";

        WaitTenSeconds();

        See("Capturing funds");
        Screen.Find("[role=status].visually-hidden").TextContent.ShouldBeEmpty();
    }

    [Fact]
    public void FurtherPage_leftOpen_doesNotMove()
    {
        Add(First, "Dispensing");
        Total = 60;
        Open("/transactions?page=2");
        See("019b6a4f-7c21");
        var before = Requests.Count;

        WaitTenSeconds();

        Requests.Count.ShouldBe(before);
    }

    [Fact]
    public async Task Api_downFromTheStart_canBeAskedAgain()
    {
        Add(First, "Completed");
        IsDown = true;
        Open("/transactions");
        See("The transactions could not be loaded");

        IsDown = false;
        await PressAsync("Try again");

        See("019b6a4f-7c21");
        SeeNo("could not be loaded");
    }

    [Fact]
    public void Api_downLater_leavesRowsAndSaysHowOldTheyAre()
    {
        Add(First, "Completed");
        Open("/transactions");
        See("019b6a4f-7c21");

        IsDown = true;
        WaitTenSeconds();
        See("This is the state from today, 12:04:41 UTC.");
        See("019b6a4f-7c21");

        IsDown = false;
        WaitTenSeconds();
        SeeNo("This is the state from");
    }

    [Fact]
    public async Task FiltersOfNarrowWindow_opened_tellTheirNumber()
    {
        Open($"/transactions?period=7d&bank={Bank}");
        var button = Screen.WaitForElement("[aria-controls=more-filters]");
        button.TextContent.ShouldContain("Filters (2)");
        button.GetAttribute("aria-expanded").ShouldBe("false");

        await button.ClickAsync();

        Screen.Find("[aria-controls=more-filters]").GetAttribute("aria-expanded").ShouldBe("true");
    }
}
