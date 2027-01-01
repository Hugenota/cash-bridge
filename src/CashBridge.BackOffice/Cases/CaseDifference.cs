using CashBridge.BackOffice.Platform;

namespace CashBridge.BackOffice.Cases;

[Flags]
public enum EvidenceSources
{
    None = 0,
    Platform = 1,
    Journal = 2,
    Bank = 4,
}

/// <summary>Finds the sources that say something else than the others. It never tells which amount is right.</summary>
public static class CaseDifference
{
    /// <param name="details">Has the journal and the bank.</param>
    /// <param name="report">See <see cref="AtmReport"/>.</param>
    public static EvidenceSources Find(CaseDetails details, HistoryEntry? report)
    {
        var results = (details.Journal?.Entries ?? []).Where(entry => entry.Dispensed is not null).ToList();
        List<(EvidenceSources Source, Money Amount)> said = [];
        Add(EvidenceSources.Platform, report?.Amount);
        Add(EvidenceSources.Journal, results.LastOrDefault()?.Dispensed);
        // As long as there is a hold, nothing was taken because nobody asked for it. That contradicts nothing.
        Add(EvidenceSources.Bank, details.Bank is { Captured.MinorUnits: 0, Held: not { MinorUnits: 0 } } ? null : details.Bank.Captured);

        var different = Compare(said);
        if (results.Select(entry => (entry.Dispensed, entry.Retracted)).Distinct().Count() > 1)
        {
            different |= EvidenceSources.Journal;
        }

        if (report is not null && results.LastOrDefault() is { } last && last.Retracted != report.Retracted)
        {
            different |= EvidenceSources.Platform | EvidenceSources.Journal;
        }

        return different;

        void Add(EvidenceSources source, Money? amount)
        {
            if (amount is not null)
            {
                said.Add((source, amount));
            }
        }
    }

    /// <summary>One against two is the different one. Otherwise nobody can point at one, so all of them are.</summary>
    private static EvidenceSources Compare(List<(EvidenceSources Source, Money Amount)> said)
    {
        var groups = said.GroupBy(one => one.Amount).ToList();
        if (groups.Count < 2)
        {
            return EvidenceSources.None;
        }

        var different = groups.Count == 2 && said.Count == 3 ? groups.Single(group => group.Count() == 1) : said.AsEnumerable();

        return different.Aggregate(EvidenceSources.None, (all, one) => all | one.Source);
    }
}
