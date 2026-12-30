using System.Globalization;
using CashBridge.BackOffice.Platform;
using CashBridge.BackOffice.Transactions;
using CashBridge.Ui;
using Microsoft.Extensions.Localization;

namespace CashBridge.BackOffice.Cases;

/// <summary>Joins what happened to the transaction with what people did about it.</summary>
internal static class CaseHistory
{
    /// <returns>From the newest to the oldest.</returns>
    public static IReadOnlyList<TransactionTimelineEntry> Describe(
        CaseDetails details, TransactionDetails transaction, NameDirectory names, IStringLocalizer texts)
    {
        var (system, report) = (texts["Actor_System"].Value, AtmReport.Find(transaction)?.Amount);
        // Only the people of this case are known here. That is enough, because one of them took every decision about it.
        var employees = new Dictionary<string, string>();
        foreach (var proposal in details.Proposals)
        {
            employees[proposal.AuthorId] = proposal.AuthorName;
            if (proposal is { EndedById: { } id, EndedByName: { } name })
            {
                employees[id] = name;
            }
        }

        List<TransactionTimelineEntry> lines =
        [
            .. transaction.History.Select(entry => FromTransaction(entry, report, names, texts, employees)),
            new(ResultTone.Attention, details.OpenedAt, texts["Case_Opened"], system),
            .. details.Evidence.Where(IsBrokenJournal).Select(evidence =>
                new TransactionTimelineEntry(ResultTone.Attention, evidence.OccurredAt, texts["Case_JournalBroken"], DescribeBreak(evidence, system, texts))),
            .. details.Proposals.SelectMany(proposal => FromProposal(proposal, details, texts, system)),
        ];
        if (details.ClosedAt is { } closedAt)
        {
            var title = texts[details.DecisionId is not null ? "Case_Closed" : details.JournalSequence is null ? "Case_ClosedFromReport" : "Case_ClosedFromJournal"];
            lines.Add(new(ResultTone.Success, closedAt, title, system));
        }

        // Sorting keeps the order of lines from the same moment, so the case opens after the event that caused it.
        return [.. lines.OrderBy(line => line.OccurredAt).Reverse()];
    }

    private static TransactionTimelineEntry FromTransaction(
        HistoryEntry entry, Money? report, NameDirectory names, IStringLocalizer texts, Dictionary<string, string> employees)
    {
        // The sentence names both amounts, so they are not repeated behind it.
        return entry is { Name: "contradictory_result", JournalSequence: not null, Amount: { } journal } && report is not null
            ? new(
                entry.To,
                entry.OccurredAt,
                texts["Case_Contradiction", TransactionEvents.Format(journal), TransactionEvents.Format(report)],
                TransactionEvents.DetailOf(entry with { Amount = null }, texts, names, employees))
            : new(entry.To, entry.OccurredAt, TransactionEvents.NameOf(entry, texts), TransactionEvents.DetailOf(entry, texts, names, employees));
    }

    private static IEnumerable<TransactionTimelineEntry> FromProposal(
        Proposal proposal, CaseDetails details, IStringLocalizer texts, string system)
    {
        yield return new(
            ResultTone.Info, proposal.CreatedAt, texts["Case_Proposed", texts.Decision(proposal.Decision, proposal.Dispensed)], proposal.AuthorName);
        if (proposal.EndedAt is not { } endedAt)
        {
            yield break;
        }

        // An approval that came to nothing is still an approval.
        if (proposal.EndedByName is { } person)
        {
            var title = proposal.Status switch
            {
                ProposalStatus.Withdrawn => "Case_Withdrawn",
                ProposalStatus.Rejected => "Case_Rejected",
                _ => "Case_Approved",
            };
            yield return new(ResultTone.Info, endedAt, texts[title], person) { Quote = proposal.EndReason };
        }

        if (proposal.Status == ProposalStatus.Outdated)
        {
            var isJournal = details.Evidence.Any(evidence => IsBrokenJournal(evidence) && evidence.OccurredAt == endedAt);
            yield return new(ResultTone.Attention, endedAt, texts[isJournal ? "Case_OutdatedByJournal" : "Case_Outdated"], system);
        }
    }

    /// <summary>The detail is the code of the reason and the first entry that cannot be trusted. People need only the entry.</summary>
    private static string DescribeBreak(CaseEvidence evidence, string system, IStringLocalizer texts) =>
        long.TryParse(evidence.Detail?.Split(' ')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? $"{system} \u00b7 {texts["Case_JournalBrokenFrom", number]}"
            : system;

    private static bool IsBrokenJournal(CaseEvidence evidence) => evidence.Reason == CaseEvidence.JournalBroken;
}
