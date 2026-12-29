namespace CashBridge.Simulators.Device.Cash;

/// <summary>
/// Chooses notes for an amount: as few as possible, only from those in the cassettes, and no more than fit in the slot.
/// Taking the largest notes first is not enough: 60 from one 50 and three 20 needs the three 20.
/// </summary>
internal sealed class DispensePlanner
{
    private const int Impossible = int.MaxValue;

    private readonly Notes _cassettes;
    private readonly long _unit;

    /// <summary>For every multiple of the unit: how many notes it takes at least.</summary>
    private readonly int[] _fewest;

    /// <summary>For every cassette and amount: how many of its notes belong to the best set.</summary>
    private readonly int[][] _taken;

    public DispensePlanner(Notes cassettes, int maxNotes)
    {
        _cassettes = new Notes(cassettes.Where(cassette => cassette.Value > 0));
        _unit = _cassettes.Aggregate(0L, (divisor, cassette) => Gcd(divisor, cassette.Key));
        var limit = _cassettes.Any() ? Math.Min(_cassettes.Total, _cassettes.First().Key * maxNotes) / _unit : 0;
        _fewest = new int[limit + 1];
        Array.Fill(_fewest, Impossible);
        _fewest[0] = 0;
        _taken = [.. _cassettes.Select(cassette => AddCassette(cassette.Key / _unit, Math.Min(cassette.Value, maxNotes), maxNotes))];
        Max = Array.FindLastIndex(_fewest, count => count != Impossible) * _unit;
    }

    public long Max { get; }

    /// <summary>Returns null when the amount cannot be paid out exactly.</summary>
    public Notes? Plan(long amount)
    {
        if (!IsPossible(amount))
        {
            return null;
        }

        var left = (int)(amount / _unit);
        var plan = new Dictionary<long, int>();
        foreach (var (cassette, taken) in _cassettes.Zip(_taken).Reverse())
        {
            if (taken[left] > 0)
            {
                plan[cassette.Key] = taken[left];
                left -= taken[left] * (int)(cassette.Key / _unit);
            }
        }

        return new Notes(plan);
    }

    public bool IsPossible(long amount) =>
        amount > 0 && amount <= Max && amount % _unit == 0 && _fewest[amount / _unit] != Impossible;

    public long? NearestBelow(long amount)
    {
        for (var units = amount > Max ? Max / Math.Max(_unit, 1) : (amount - 1) / Math.Max(_unit, 1); units > 0; units--)
        {
            if (_fewest[units] != Impossible)
            {
                return units * _unit;
            }
        }

        return null;
    }

    public long? NearestAbove(long amount)
    {
        for (var units = (amount / Math.Max(_unit, 1)) + 1; amount >= 0 && units < _fewest.Length; units++)
        {
            if (_fewest[units] != Impossible)
            {
                return units * _unit;
            }
        }

        return null;
    }

    private static long Gcd(long a, long b) => b == 0 ? a : Gcd(b, a % b);

    private int[] AddCassette(long denomination, int count, int maxNotes)
    {
        var before = (int[])_fewest.Clone();
        var taken = new int[_fewest.Length];
        for (var amount = 0L; amount < _fewest.Length; amount++)
        {
            for (var notes = 1; notes <= count && notes * denomination <= amount; notes++)
            {
                var rest = before[amount - (notes * denomination)];
                if (rest != Impossible && rest + notes <= maxNotes && rest + notes < _fewest[amount])
                {
                    (_fewest[amount], taken[amount]) = (rest + notes, notes);
                }
            }
        }

        return taken;
    }
}
