extern alias BackOffice;

using System.Net;
using BackOffice::CashBridge.BackOffice.Cases;
using BackOffice::CashBridge.BackOffice.Platform;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class CaseDecisionTests : CaseScreenTest
{
    [Fact]
    public async Task Decision_proposed_isSentWithTheVersionThatWasSeen()
    {
        AddCase();
        Accept(saved => (saved["status"], saved["allowedDecisions"], saved["proposals"]) =
            ("Proposed", Array.Empty<string>(), new[] { Proposal(author: Employee) }));
        Open(CaseAddress);
        See("How much did the ATM pay out?");
        Screen.FindAll("input[checked]").ShouldBeEmpty();
        Screen.Find("#justification").TextContent.ShouldBeEmpty();

        await ChooseAsync("CashDispensed");
        await FillAsync("#dispensed", "300");
        See("The bank will take 300.00\u00a0z\u0142 and release 300.00\u00a0z\u0142.");
        await FillAsync("#justification", $"  {Why} ");
        await SubmitAsync();

        See("The proposal awaits approval Decision Paid out 300.00\u00a0z\u0142 Proposed by olga 12:01:07 UTC");
        var step = Steps.ShouldHaveSingleItem();
        step.Name.ShouldBe("propose");
        step.Body.GetProperty("version").GetString().ShouldBe("3.4");
        step.Body.GetProperty("decision").GetString().ShouldBe("CashDispensed");
        step.Body.GetProperty("dispensed").GetProperty("minorUnits").GetInt64().ShouldBe(30_000);
        step.Body.GetProperty("justification").GetString().ShouldBe(Why);
    }

    [Fact]
    public async Task Form_incomplete_saysWhatIsMissingAndSendsNothing()
    {
        AddCase();
        Open(CaseAddress);
        See("Nothing changes until then.");

        await SubmitAsync();
        See("Choose one of these.");
        See("Explain it in 10 to 500 characters.");

        await ChooseAsync("CashDispensed");
        await FillAsync("#dispensed", "600.01");
        await FillAsync("#justification", "123456789 ");
        await SubmitAsync();
        See("Enter an amount from 0.01 to 600.00\u00a0z\u0142");
        See("Explain it in 10 to 500 characters.");
        Steps.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("300", 30_000L)]
    [InlineData("0.01", 1L)]
    [InlineData(" 1,000.5 z\u0142", 100_050L)]
    [InlineData("1000\u00a0PLN", 100_000L)]
    [InlineData("280 EUR", null)]
    [InlineData("280 \u20ac", null)]
    [InlineData("0", null)]
    [InlineData("1000.51", null)]
    [InlineData("300,50", null)]
    [InlineData("-5", null)]
    [InlineData("1e2", null)]
    [InlineData("3.005", null)]
    [InlineData("", null)]
    [InlineData("99999999999999999999", null)]
    public void Amount_typed_isNeverMisread(string text, long? expected) =>
        (new DecisionDraft { AmountText = text }.AmountUpTo(new Money(100_050, "PLN"))?.MinorUnits).ShouldBe(expected);

    [Theory]
    [InlineData("280 EUR", 28_000L)]
    [InlineData("280 \u20ac", 28_000L)]
    [InlineData("280 PLN", null)]
    [InlineData("280 z\u0142", null)]
    public void Amount_inEuro_acceptsOnlyEuro(string text, long? expected) =>
        (new DecisionDraft { AmountText = text }.AmountUpTo(new Money(100_050, "EUR"))?.MinorUnits).ShouldBe(expected);

    [Fact]
    public void LateResult_opened_offersOnlyWhatIsAllowed()
    {
        AddCase(reason: "LateResult")["allowedDecisions"] = new[] { "SettledOutside" };

        Open(CaseAddress);

        See("Settle this case outside the system This transaction is already finished, so the system can send nothing more to the bank.");
        SeeNo("How much did the ATM pay out?");
        See("Settled outside the system The system will send nothing to the bank.");
        Screen.FindAll("input[type=radio]").Count.ShouldBe(1);
        Screen.FindAll("input[checked]").ShouldBeEmpty();
    }

    // The answer was lost, so nobody knows. The key makes sure that the second one counts as the same.
    [Fact]
    public async Task Answer_lost_sameDecisionGoesWithTheSameKey()
    {
        AddCase();
        OnStep = _ => throw new HttpRequestException("No connection.");
        Open(CaseAddress);
        await ChooseAsync("SettledOutside");
        await FillAsync("#justification", Why);

        await SubmitAsync();
        See("The service has not answered. Send it again, the decision will count once.");
        await SubmitAsync();
        await FillAsync("#justification", Why + " And more.");
        await SubmitAsync();

        var keys = Steps.Select(step => step.Key).ToList();
        keys.Count.ShouldBe(3);
        keys[1].ShouldBe(keys[0]);
        keys[2].ShouldNotBe(keys[0]);
    }

    [Fact]
    public async Task Case_changedBeforeTheDecision_keepsOnlyTheExplanation()
    {
        AddCase();
        OnStep = _ =>
        {
            Cases[0]["version"] = "4.5";
            Cases[0]["journal"] = Journal(JournalResult(39, 60_000));
            Cases[0]["evidence"] = new object[]
            {
                new { number = 1, reason = "ContradictoryResult", occurredAt = "2026-12-30T11:47:02Z" },
                new { number = 2, reason = "ContradictoryResult", occurredAt = "2026-12-30T12:04:00Z" },
            };

            return Refuse(HttpStatusCode.Conflict, "case_changed");
        };
        Open(CaseAddress);
        await ChooseAsync("NothingDispensed");
        await FillAsync("#justification", Why);

        await SubmitAsync();

        See("This case has just changed The ATM sent a new result. Your decision was not saved. Check the evidence again.");
        See("Entry 38");
        Screen.FindAll("form textarea").ShouldBeEmpty();
        SeeFocusOn("Show new data");

        await PressAsync("Show new data");
        See("Entry 39");
        Screen.FindAll("input[checked]").ShouldBeEmpty();
        Screen.Find("#justification").GetAttribute("value").ShouldBe(Why);
    }

    // The evidence must not change under the hand of somebody who is about to press the button.
    [Fact]
    public void Case_changedWhileSomebodyDecides_waitsForThem()
    {
        AddCase("Proposed")["proposals"] = new[] { Proposal() };
        Open(CaseAddress);
        See("Approve and take 300.00\u00a0z\u0142");

        (Cases[0]["version"], Cases[0]["status"], Cases[0]["proposals"]) = ("5.5", "Open", new[] { Proposal("Withdrawn", endedBy: "8") });
        WaitTenSeconds();

        See("This case has just changed mark ended the last proposal. Check the evidence before you decide.");
        SeeNo("Approve and take");
        See("Awaiting approval");
        // The person may be reading something else on the page.
        JavaScript.VerifyNotInvoke("Blazor._internal.domWrapper.focus");
    }

    [Fact]
    public async Task OwnProposal_cannotBeApprovedButWithdrawn()
    {
        AddCase("Proposed")["proposals"] = new[] { Proposal(author: Employee) };
        Accept(saved => (saved["status"], saved["proposals"]) = ("Open", new[] { Proposal("Withdrawn", Employee, endedBy: Employee) }));
        Open(CaseAddress);

        See("This is your proposal, so somebody else must approve it.");
        SeeNo("Approve and");
        SeeNo("Reject");
        await PressAsync("Withdraw proposal");

        See("Proposal withdrawn 12:02:16 UTC \u00b7 olga");
        Steps.ShouldHaveSingleItem().Name.ShouldBe("take-back");
    }

    [Theory]
    [InlineData("CashDispensed", 30_000L, "Approve and take 300.00\u00a0z\u0142", "The bank will take 300.00\u00a0z\u0142 and release 300.00\u00a0z\u0142.")]
    [InlineData("CashDispensed", 60_000L, "Approve and take 600.00\u00a0z\u0142", "The bank will take 600.00\u00a0z\u0142.")]
    [InlineData("NothingDispensed", null, "Approve and release 600.00\u00a0z\u0142", "The bank will release all 600.00\u00a0z\u0142.")]
    [InlineData("SettledOutside", null, "Approve settlement", "The system will send nothing to the bank.")]
    public async Task ProposalOfSomebodyElse_approved_namesTheEffectAndIsFollowed(string decision, long? dispensed, string button, string effect)
    {
        AddCase("Proposed")["proposals"] = new[] { Proposal(decision: decision, dispensed: dispensed) };
        Accept(saved => (saved["status"], saved["proposals"]) =
            ("Approved", new[] { Proposal("Approved", decision: decision, dispensed: dispensed, endedBy: Employee) }));
        Open(CaseAddress);
        See(effect);
        See($"Justification {Why}");

        await PressAsync(button);
        See("Carrying out the decision. This usually takes a second.");
        See("Approved 12:02:16 UTC \u00b7 olga");
        Steps.ShouldHaveSingleItem().Name.ShouldBe("approve");
        Clock.AdvanceAndSettle(TimeSpan.FromSeconds(10));
        See("This is taking longer than usual.");

        (Cases[0]["status"], Cases[0]["version"], Cases[0]["closedAt"], Cases[0]["decisionId"]) =
            ("Closed", "6.6", "2026-12-30T12:04:50Z", "019b6a51-0000-7000-8000-0000000000d1");
        Clock.AdvanceAndSettle(TimeSpan.FromSeconds(5));
        See("Decision carried out");
        Screen.FindAll("[role=status]").Select(TextOf).ShouldContain("Closed");
    }

    // The decision is carried out before the bank answers. The bank may even refuse.
    [Theory]
    [InlineData("Capturing", "Completed", 30_000L, 0L, null, "300.00\u00a0z\u0142 taken from the account Last known hold 0.00\u00a0z\u0142 Last refusal none")]
    [InlineData("Reversing", "Reversed", 0L, 0L, null, "0.00\u00a0z\u0142 taken from the account Last known hold 0.00\u00a0z\u0142 Last refusal none")]
    [InlineData("Capturing", "ReconciliationRequired", 0L, null, "hold_expired", "0.00\u00a0z\u0142 taken from the account Last known hold unknown Last refusal hold_expired")]
    public void Case_closed_isRefreshedUntilTheBankAnswers(
        string during, string after, long captured, long? held, string? refusal, string expected)
    {
        var added = AddCase("Closed");
        Rows[0]["status"] = during;
        added["bank"] = new { held = (object?)null, captured = (object?)null, refusal = (string?)null };
        Open(CaseAddress);
        See("Demo Bank unknown taken from the account Last known hold unknown");

        Clock.AdvanceAndSettle(TimeSpan.FromMinutes(1));
        See("Demo Bank unknown taken from the account");
        Rows[0]["status"] = after;
        added["bank"] = new { held = held is { } amount ? Money(amount) : null, captured = Money(captured), refusal };
        WaitTenSeconds();
        See($"Demo Bank {expected}");

        // Nothing can change any more.
        Requests.Clear();
        Clock.AdvanceAndSettle(TimeSpan.FromSeconds(30));
        Requests.ShouldNotContain(path => path.EndsWith(CaseId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rejection_needsAReason()
    {
        AddCase("Proposed")["proposals"] = new[] { Proposal() };
        Accept(saved => (saved["status"], saved["proposals"]) = ("Open", new[] { Proposal("Rejected", endedBy: Employee, endReason: Why) }));
        Open(CaseAddress);
        See("Approval cannot be undone.");

        await PressAsync("Reject");
        await SubmitAsync();
        See("Explain it in 10 to 500 characters.");
        await PressAsync("Cancel");
        SeeFocusOn("Reject");
        await PressAsync("Reject");
        await FillAsync("#reason", Why);
        await SubmitAsync();

        See($"Proposal rejected 12:02:16 UTC \u00b7 olga {Why}");
        Steps.ShouldHaveSingleItem().Body.GetProperty("reason").GetString().ShouldBe(Why);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "own_proposal", "Somebody else must approve your proposal.")]
    [InlineData(HttpStatusCode.Forbidden, null, "Your role does not allow decisions any more. Nothing was saved.")]
    [InlineData(HttpStatusCode.BadRequest, "something_new", "The decision was not saved.")]
    [InlineData(HttpStatusCode.InternalServerError, null, "The service has not answered.")]
    public async Task Step_refused_isExplainedOnTheSameScreen(HttpStatusCode status, string? code, string expected)
    {
        AddCase("Proposed")["proposals"] = new[] { Proposal() };
        OnStep = _ => Refuse(status, code);
        Open(CaseAddress);
        See("Approve and take");

        await PressAsync("Approve and take");

        See(expected);
        See("ATM journal");
    }

    // The second character turns the direction of writing around, so without a separate element it could rearrange the text next to it.
    [Fact]
    public void WordsOfAPerson_withMarkupAndDirection_stayPlainAndSeparate()
    {
        const string Words = "<b>Take\u202e 600</b> <img src=x onerror=alert(1)>";
        AddCase("Proposed")["proposals"] = new[] { Proposal("Rejected", endedBy: "8", endReason: Words), Proposal(text: Words) };

        Open(CaseAddress);

        See($"Justification {Words}");
        Screen.Find("section[aria-labelledby=case-decision] bdi").TextContent.ShouldBe(Words);
        Screen.Find("section[aria-labelledby=case-history] bdi").TextContent.ShouldBe(Words);
        Screen.FindAll("main img").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("Proposed")]
    public void Case_beforeTheDecision_tellsHowLongItWaits(string status)
    {
        AddCase(status)["proposals"] = status == "Open" ? [] : new[] { Proposal() };

        Open(CaseAddress);

        See("1 Sample Street, Warsaw Waiting for 17 min");
    }

    [Fact]
    public void Decision_notCarriedOut_isExplainedAboveAnEmptyForm()
    {
        AddCase()["proposals"] = new[] { Proposal("Outdated", endedBy: Employee) };

        Open(CaseAddress);

        See("The decision was not carried out The ATM sent a new result at the same moment.");
        See("Proposal outdated: the ATM sent a new result 12:02:16 UTC \u00b7 system Approved 12:02:16 UTC \u00b7 olga Proposed: Paid out 300.00\u00a0z\u0142 12:01:07 UTC \u00b7 mark");
    }

    [Fact]
    public void Case_closedByTheJournal_namesTheEntry()
    {
        var added = AddCase("Closed", "ReportMissing");
        (added["closedAt"], added["journalSequence"]) = ("2026-12-30T12:03:40Z", 42);

        Open(CaseAddress);

        See("Closed by the system Result Paid out 600.00\u00a0z\u0142 Evidence journal entry no. 42 Closed 12:03:40 UTC The ATM signature is valid");
        See("Closed from the journal 12:03:40 UTC \u00b7 system");
        SeeNo("Waiting for");
    }

    [Fact]
    public void Case_unknown_leadsBackToTheList()
    {
        Open(CaseAddress);

        See("No such case");
        Screen.Find("a.back").GetAttribute("href").ShouldBe("/cases");
    }
}

public sealed class CaseReadOnlyTests() : CaseScreenTest("Auditor")
{
    [Theory]
    [InlineData("Open", "The case awaits a decision")]
    [InlineData("Proposed", "The proposal awaits approval")]
    public void Auditor_seesEverythingAndDecidesNothing(string status, string title)
    {
        AddCase(status)["proposals"] = status == "Open" ? [] : new[] { Proposal() };

        Open(CaseAddress);

        See(title);
        See("The operations team makes the decision. You have read-only access.");
        See("ATM journal");
        Screen.FindAll("main form, main input, main button").ShouldBeEmpty();
    }
}
