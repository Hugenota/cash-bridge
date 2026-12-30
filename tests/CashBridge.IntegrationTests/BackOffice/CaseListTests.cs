using Bunit;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class CaseListTests : CaseScreenTest
{
    [Fact]
    public void Queue_opened_showsWhatWaitsAndForHowLong()
    {
        AddCase();
        AddCase("Proposed", "CaptureRejected", Second)["openedAt"] = "2026-12-28T09:04:40Z";
        AddCase("Approved", "<b>NewReason</b>", First)["openedAt"] = "2026-12-30T09:54:41Z";

        Open("/cases");

        See("Open (3) Closed");
        See("019b6a4f-7c21 The report and the journal of the ATM show different amounts Awaiting decision 600.00\u00a0z\u0142 17 min");
        See("The bank refused to take the funds Awaiting approval 600.00\u00a0z\u0142 2 d 3 h");
        See("<b>NewReason</b> Carrying out 600.00\u00a0z\u0142 2 h 10 min");
        Screen.Find("nav .side-navigation-count").TextContent.ShouldBe("3");
        Requests.ShouldContain("/admin/cases?closed=false&page=1&pageSize=25");
    }

    [Fact]
    public void ClosedCases_opened_showWhenTheyWereClosed()
    {
        AddCase("Closed")["closedAt"] = "2026-12-29T10:00:00Z";

        Open("/cases?closed=true&page=2");

        See("Cases that are already settled. The latest are at the top.");
        See("Closed 600.00\u00a0z\u0142 29 Dec 2026, 10:00:00 UTC");
        Screen.Find(".kinds [aria-current]").TextContent.ShouldBe("Closed");
        Requests.ShouldContain("/admin/cases?closed=true&page=2&pageSize=25");
    }

    [Theory]
    [InlineData("/cases?closed=%3Cscript%3E&page=-1")]
    [InlineData("/cases?closed=1&page=99999999999")]
    public void Address_withUnknownValues_showsTheUsualList(string address)
    {
        Open(address);

        See("No open cases");
        Requests.ShouldContain("/admin/cases?closed=false&page=1&pageSize=25");
        Screen.FindAll(".side-navigation-count").ShouldBeEmpty();
    }

    [Fact]
    public async Task Api_down_isExplainedAndCanBeTriedAgain()
    {
        AddCase();
        IsDown = true;
        Open("/cases");
        See("The cases could not be loaded");

        IsDown = false;
        await PressAsync("Try again");
        See("Awaiting decision");

        IsDown = true;
        WaitTenSeconds();
        See("The service is not responding. This is the state from today, 12:04:41 UTC.");
        See("Awaiting decision");
    }

    [Fact]
    public void Transaction_withOpenCase_leadsToIt()
    {
        AddCase();

        Open($"/transactions/{First}");

        See("A person will decide. Open case");
        Screen.Find(".open-case").GetAttribute("href").ShouldBe(CaseAddress);
    }

    // The amounts of the bank are an extra. The way to the case must not depend on them.
    [Fact]
    public void Transaction_whoseCaseCannotBeRead_stillLeadsToIt()
    {
        AddCase();
        BrokenPath = $"/admin/cases/{CaseId}";

        Open($"/transactions/{First}");

        See("A person will decide. Open case");
        See("On hold at the bank unknown");
        Screen.Find(".open-case").GetAttribute("href").ShouldBe(CaseAddress);
    }
}
