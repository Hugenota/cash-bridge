using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>Has a case about a withdrawal of 600 zl, whose report says 600 zl and whose journal says 300 zl.</summary>
public abstract class CaseScreenTest(string role = "Operations") : TransactionScreenTest(role)
{
    protected const string CaseId = "019b6a50-0000-7000-8000-0000000000c1";
    protected const string CaseAddress = $"/cases/{CaseId}";
    protected const string Why = "The camera shows three notes.";

    private protected Dictionary<string, object?> AddCase(string status = "Open", string reason = "ContradictoryResult", string id = CaseId)
    {
        if (Rows.Count == 0)
        {
            object[] reported = reason == "ReportMissing"
                ? [Event("report_not_found", "ReconciliationRequired", "system", "11:47:02")]
                : [Event("dispensed", "Capturing", $"device:{Atm}", "11:45:48", 60_000), Entry("contradictory_result", "11:47:02", 30_000, 38)];
            Add(First, "ReconciliationRequired",
            [
                Event("authorized", "Authorized", "client:demo-bank", "11:45:30"),
                Event("dispensing_started", "Dispensing", $"device:{Atm}", "11:45:31"),
                .. reported,
            ])["amount"] = Money(60_000);
        }

        var added = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["transactionId"] = First,
            ["deviceId"] = Atm,
            ["providerId"] = Bank,
            ["reason"] = reason,
            ["status"] = status,
            ["version"] = "3.4",
            ["amount"] = Money(60_000),
            ["openedAt"] = "2026-12-30T11:47:02Z",
            ["closedAt"] = null,
            ["decisionId"] = null,
            ["journalSequence"] = null,
            ["allowedDecisions"] = status == "Open" ? new[] { "CashDispensed", "NothingDispensed", "SettledOutside" } : [],
            ["platform"] = new { transactionStatus = "ReconciliationRequired", isClaimed = true, dispensed = Money(60_000), retracted = (object?)null },
            ["journal"] = Journal(JournalResult(38, 30_000)),
            ["bank"] = new { holdReference = "hold-1", held = Money(60_000), captured = Money(0), refusal = (string?)null },
            ["evidence"] = new object[] { new { number = 1, reason, transactionSequence = 4, detail = (string?)null, occurredAt = "2026-12-30T11:47:02Z" } },
            ["proposals"] = Array.Empty<object>(),
        };
        Cases.Add(added);

        return added;
    }

    private protected static object Entry(string name, string time, long amount, long journalSequence) => new
    {
        sequence = 4,
        name,
        to = "ReconciliationRequired",
        actor = $"device:{Atm}",
        occurredAt = $"2026-12-30T{time}Z",
        amount = Money(amount),
        journalSequence,
    };

    private protected static object Journal(params object[] entries) => Journal(isIntact: true, isTraceMissing: false, entries);

    private protected static object Journal(bool isIntact, bool isTraceMissing, params object[] entries) => new { isIntact, isTraceMissing, entries };

    private protected static object JournalResult(long sequence, long? dispensed, long? retracted = null) => new
    {
        sequence,
        type = dispensed is null ? "DispenseIntent" : "DispenseResult",
        dispensed = dispensed is { } amount ? Money(amount) : null,
        retracted = retracted is { } back ? Money(back) : null,
        receivedAt = "2026-12-30T11:47:02Z",
    };

    private protected static object Proposal(
        string status = "Waiting", string author = "8", string decision = "CashDispensed", long? dispensed = 30_000, string? endedBy = null, string? endReason = null, string text = Why) => new
        {
            id = "019b6a51-0000-7000-8000-0000000000d1",
            decision,
            dispensed = dispensed is { } amount ? Money(amount) : null,
            justification = text,
            status,
            authorId = author,
            authorName = author == Employee ? "olga" : "mark",
            createdAt = "2026-12-30T12:01:07Z",
            endedById = endedBy,
            endedByName = endedBy is null ? null : endedBy == Employee ? "olga" : "mark",
            endedAt = status == "Waiting" ? null : "2026-12-30T12:02:16Z",
            endReason,
        };

    private protected static HttpResponseMessage Refuse(HttpStatusCode status, string? code) =>
        new(status) { Content = JsonContent.Create(new { code }, mediaType: new("application/problem+json")) };

    /// <summary>Saves the step, so the case looks as <paramref name="change"/> leaves it.</summary>
    private protected void Accept(Action<Dictionary<string, object?>> change) => OnStep = _ =>
    {
        change(Cases[0]);
        Cases[0]["version"] = Cases[0]["version"] + "1";

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Cases[0]) };
    };

    /// <summary>The button got the focus last, so the keyboard continues there.</summary>
    private protected void SeeFocusOn(string name) => Screen.WaitForAssertion(() =>
    {
        var focused = (ElementReference)JavaScript.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0]!;
        TextOf(Screen.FindAll("main button").Single(button => button.GetAttribute("blazor:elementreference") == focused.Id)).ShouldBe(name);
    });

    private protected Task ChooseAsync(string decision) => Screen.WaitForElement($"input[value={decision}]").ChangeAsync(new() { Value = decision });

    private protected Task FillAsync(string field, string text) => Screen.WaitForElement(field).InputAsync(new() { Value = text });

    private protected Task SubmitAsync() => Screen.Find("section[aria-labelledby=case-decision] form").SubmitAsync();
}
