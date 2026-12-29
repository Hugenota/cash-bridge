using System.Globalization;
using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Json;

namespace CashBridge.SharedKernel;

/// <summary>
/// An amount in minor units (for example grosz or cent) of one currency. Mixing currencies and exceeding the range
/// are programming errors, so they throw instead of returning a <see cref="Result"/>.
/// </summary>
[JsonConverter(typeof(MoneyJsonConverter))]
public readonly record struct Money
{
    // Null only in default(Money), which the language always allows for a struct.
    private readonly Currency? _currency;

    public Money(long minorUnits, Currency currency)
    {
        MinorUnits = minorUnits;
        Currency = currency;
    }

    public long MinorUnits { get; init; }

    public Currency Currency
    {
        get => _currency ?? throw new InvalidOperationException("This money has no currency, because it was never assigned.");

        // Not public: "money with { Currency = ... }" would change the currency without converting the amount.
        private init
        {
            ArgumentNullException.ThrowIfNull(value);
            _currency = value;
        }
    }

    public static Money operator +(Money left, Money right) =>
        new(checked(left.MinorUnits + right.MinorUnits), CommonCurrency(left, right));

    public static Money operator -(Money left, Money right) =>
        new(checked(left.MinorUnits - right.MinorUnits), CommonCurrency(left, right));

    public static bool operator <(Money left, Money right) => Compare(left, right) < 0;

    public static bool operator >(Money left, Money right) => Compare(left, right) > 0;

    public static bool operator <=(Money left, Money right) => Compare(left, right) <= 0;

    public static bool operator >=(Money left, Money right) => Compare(left, right) >= 0;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{MinorUnits} {_currency?.Code ?? "(no currency)"} minor units");

    private static int Compare(Money left, Money right)
    {
        CommonCurrency(left, right);

        return left.MinorUnits.CompareTo(right.MinorUnits);
    }

    private static Currency CommonCurrency(Money left, Money right) =>
        left.Currency == right.Currency
            ? left.Currency
            : throw new InvalidOperationException($"Cannot combine {left.Currency} with {right.Currency}.");
}
