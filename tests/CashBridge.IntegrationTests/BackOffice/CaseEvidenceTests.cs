extern alias BackOffice;

using BackOffice::CashBridge.BackOffice.Cases;
using BackOffice::CashBridge.BackOffice.Platform;
using Bunit;
using CashBridge.Ui;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class CaseEvidenceTests : CaseScreenTest
{
    private const string NoProof = "This does not prove that no cash came out.";

    private IEnumerable<string> Cards => Screen.FindAll(".evidence").Select(TextOf);

    [Fact]
    public void Case_opened_showsThreeSourcesAndTheHistory()
    {
        AddCase();

        Open(CaseAddress);

        See("Case 019b6a4f-7c21 The report and the journal of the ATM show different amounts \u00b7 1 Sample Street, Warsaw Waiting for 17 min Awaiting decision");
        Cards.ShouldBe(
        [
            "CashBridge Difference 600.00\u00a0z\u0142 paid out per the ATM report Ordered 600.00\u00a0z\u0142 Report from 11:45:48 UTC",
            "ATM journal Difference 300.00\u00a0z\u0142 paid out per the journal Entry 38 Journal complete",
            "Demo Bank 0.00\u00a0z\u0142 taken from the account Last known hold 600.00\u00a0z\u0142 Last refusal none",
        ]);
        Screen.FindAll(".rz-timeline-item").Select(TextOf).ShouldBe(
        [
            "Case opened 11:47:02 UTC \u00b7 system",
            "The journal says 300.00\u00a0z\u0142, the report 600.00\u00a0z\u0142 11:47:02 UTC \u00b7 ATM, journal entry 38",
            "Result from the ATM 11:45:48 UTC \u00b7 ATM \u00b7 600.00\u00a0z\u0142",
            "Dispensing cash 11:45:31 UTC \u00b7 ATM",
            "Authorized 11:45:30 UTC \u00b7 Demo Bank",
        ]);
    }

    // A calm "complete, no entries" would be read as a proof that the cash stayed inside.
    [Theory]
    [InlineData("Open")]
    [InlineData("Proposed")]
    [InlineData("Approved")]
    [InlineData("Closed")]
    public void Journal_withoutTrace_warnsInEveryState(string status)
    {
        var added = AddCase(status, "ReportMissing");
        added["platform"] = new { transactionStatus = "ReconciliationRequired", isClaimed = true, dispensed = (object?)null, retracted = (object?)null };
        added["journal"] = Journal(isIntact: true, isTraceMissing: true);

        Open(CaseAddress);

        See($"ATM journal unknown paid out per the journal Entry none No record of this withdrawal The ATM took the command, but its journal says nothing about it. {NoProof}");
        SeeNo("complete");
        See("CashBridge unknown paid out per the ATM report Ordered 600.00\u00a0z\u0142 Report from none");
        SeeNo("Difference");
    }

    [Fact]
    public void Journal_broken_isMarkedNextToItsVerifiedEntries()
    {
        var added = AddCase();
        added["journal"] = Journal(isIntact: false, isTraceMissing: false, JournalResult(36, null), JournalResult(38, 30_000), JournalResult(40, 60_000, 20_000));
        added["evidence"] = new object[] { new { number = 2, reason = "JournalBroken", detail = "sequence_gap 39", occurredAt = "2026-12-30T11:50:00Z" } };

        Open(CaseAddress);

        See("600.00\u00a0z\u0142 paid out per the journal Taken back by the ATM 200.00\u00a0z\u0142 Entry 40 Entry 38 300.00\u00a0z\u0142 Journal damaged or replaced");
        See("Entries received earlier still have a verified signature.");
        See("The ATM journal was damaged or replaced 11:50:00 UTC \u00b7 system \u00b7 from journal entry 39");
        SeeNo("sequence_gap");
    }

    [Fact]
    public void Bank_afterRefusal_neverShowsZeroForUnknown()
    {
        var added = AddCase(reason: "CashRetracted");
        added["bank"] = new { held = (object?)null, captured = (object?)null, refusal = "<b>hold_not_found</b>" };
        added["journal"] = null;

        Open(CaseAddress);

        See("Demo Bank unknown taken from the account Last known hold unknown Last refusal <b>hold_not_found</b>");
        See("The ATM got no command for this withdrawal.");
        See("600.00\u00a0z\u0142 paid out per the ATM report Taken back by the ATM unknown");
    }

    // The transaction has the amount from the decision then, but the ATM never said that.
    [Fact]
    public void Report_afterTheDecision_staysWhatTheAtmSaid()
    {
        var added = AddCase("Closed");
        added["platform"] = new { transactionStatus = "Completed", isClaimed = true, dispensed = Money(30_000), retracted = (object?)null };
        added["bank"] = new { held = Money(0), captured = Money(30_000), refusal = (string?)null };

        Open(CaseAddress);

        See("CashBridge Difference 600.00\u00a0z\u0142 paid out per the ATM report");
        See("The journal says 300.00\u00a0z\u0142, the report 600.00\u00a0z\u0142");
        Cards.Count(card => card.Contains("Difference", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Theory]
    [InlineData(600L, 600L, 0L, 600L, EvidenceSources.None)]
    [InlineData(600L, 300L, 0L, 600L, EvidenceSources.Platform | EvidenceSources.Journal)]
    [InlineData(600L, 300L, 600L, 0L, EvidenceSources.Journal)]
    [InlineData(300L, 300L, 600L, 0L, EvidenceSources.Bank)]
    [InlineData(600L, 300L, 100L, 0L, EvidenceSources.Platform | EvidenceSources.Journal | EvidenceSources.Bank)]
    [InlineData(null, 300L, 0L, 0L, EvidenceSources.Journal | EvidenceSources.Bank)]
    [InlineData(null, 300L, 0L, null, EvidenceSources.None)]
    [InlineData(null, null, null, null, EvidenceSources.None)]
    public void Difference_betweenSources_isMarkedWithoutGuessing(
        long? report, long? journal, long? captured, long? held, EvidenceSources expected)
    {
        var details = new CaseDetails
        {
            Id = Guid.NewGuid(),
            TransactionId = Guid.NewGuid(),
            DeviceId = Guid.NewGuid(),
            ProviderId = Guid.NewGuid(),
            Reason = "ContradictoryResult",
            Status = CaseStatus.Open,
            Amount = new Money(600, "PLN"),
            OpenedAt = default,
            ClosedAt = null,
            Version = "1.1",
            AllowedDecisions = [],
            Platform = new PlatformEvidence(true, null, null),
            Journal = new JournalEvidence(true, false, [new JournalEntry(1, "DispenseResult", Amount(journal), null, default)]),
            Bank = new BankEvidence(Amount(held), Amount(captured), null),
            Evidence = [],
            Proposals = [],
        };

        var reported = Amount(report) is { } amount
            ? new HistoryEntry { Name = "dispensed", To = TransactionStatus.Capturing, Actor = "device:1", OccurredAt = default, Amount = amount }
            : null;
        CaseDifference.Find(details, reported).ShouldBe(expected);

        static Money? Amount(long? value) => value is { } amount ? new Money(amount, "PLN") : null;
    }
}
