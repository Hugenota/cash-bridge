using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class MoneyTests
{
    [Fact]
    public void SameCurrency_added_sumsMinorUnits() => (Pln(50_000) + Pln(1)).ShouldBe(Pln(50_001));

    [Fact]
    public void SameCurrency_subtracted_returnsDifference() => (Pln(100) - Pln(250)).ShouldBe(Pln(-150));

    [Fact]
    public void EqualAmountsInDifferentCurrencies_compared_areNotEqual() => Pln(100).ShouldNotBe(Eur(100));

    public static TheoryData<Func<Money, Money, object>> BinaryOperations => new()
    {
        (left, right) => left + right,
        (left, right) => left - right,
        (left, right) => left < right,
        (left, right) => left > right,
        (left, right) => left <= right,
        (left, right) => left >= right,
    };

    [Theory]
    [MemberData(nameof(BinaryOperations))]
    public void DifferentCurrencies_combined_throws(Func<Money, Money, object> operation) =>
        Should.Throw<InvalidOperationException>(() => operation(Pln(100), Eur(100)));

    [Theory]
    [MemberData(nameof(BinaryOperations))]
    public void DefaultMoney_combined_throws(Func<Money, Money, object> operation)
    {
        Should.Throw<InvalidOperationException>(() => operation(default, default));
        Should.Throw<InvalidOperationException>(() => operation(Pln(100), default));
        Should.Throw<InvalidOperationException>(() => operation(default, Pln(100)));
    }

    [Fact]
    public void MaximumAmount_increased_throwsOverflow() =>
        Should.Throw<OverflowException>(() => Pln(long.MaxValue) + Pln(1));

    [Fact]
    public void MinimumAmount_decreased_throwsOverflow() =>
        Should.Throw<OverflowException>(() => Pln(long.MinValue) - Pln(1));

    [Fact]
    public void MinimumAmount_subtracted_throwsOverflow() =>
        Should.Throw<OverflowException>(() => Pln(0) - Pln(long.MinValue));

    [Theory]
    [InlineData(1, 2, true, false)]
    [InlineData(2, 1, false, true)]
    [InlineData(2, 2, false, false)]
    public void SameCurrency_compared_ordersByAmount(long left, long right, bool less, bool greater)
    {
        (Pln(left) < Pln(right)).ShouldBe(less);
        (Pln(left) > Pln(right)).ShouldBe(greater);
        (Pln(left) <= Pln(right)).ShouldBe(!greater);
        (Pln(left) >= Pln(right)).ShouldBe(!less);
    }

    [Fact]
    public void MissingCurrency_usedInConstructor_throws() =>
        Should.Throw<ArgumentNullException>(() => new Money(100, null!));

    [Fact]
    public void ExistingMoney_currencyReplaced_isImpossible() =>
        typeof(Money).GetProperty(nameof(Money.Currency))!.SetMethod!.IsPublic.ShouldBeFalse();

    [Fact]
    public void DefaultMoney_currencyRead_throws() =>
        Should.Throw<InvalidOperationException>(() => default(Money).Currency);

    [Fact]
    public void Money_printed_showsAmountAndCurrency()
    {
        Pln(-50_000).ToString().ShouldBe("-50000 PLN minor units");
        default(Money).ToString().ShouldBe("0 (no currency) minor units");
    }

    private static Money Pln(long minorUnits) => new(minorUnits, Currency.PLN);

    private static Money Eur(long minorUnits) => new(minorUnits, Currency.EUR);
}
