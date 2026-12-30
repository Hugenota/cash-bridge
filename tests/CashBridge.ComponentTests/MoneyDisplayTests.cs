using Bunit;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

public sealed class MoneyDisplayTests : UiTestContext
{
    // \u0142 is the last letter of the zloty symbol. \u00a0 is a no-break space, so an amount never splits into two lines.
    [Theory]
    [InlineData("en", 50_000, "PLN", "500.00\u00a0z\u0142")]
    [InlineData("pl", 50_000, "PLN", "500,00\u00a0z\u0142")]
    [InlineData("en", 123_456_789, "EUR", "1,234,567.89\u00a0€")]
    [InlineData("pl", 123_456_789, "EUR", "1\u00a0234\u00a0567,89\u00a0€")]
    [InlineData("en", 5, "PLN", "0.05\u00a0z\u0142")]
    [InlineData("en", 0, "PLN", "0.00\u00a0z\u0142")]
    [InlineData("en", -50, "PLN", "-0.50\u00a0z\u0142")]
    public void Amount_displayed_followsLanguage(string language, long minorUnits, string currency, string expected)
    {
        UseLanguage(language);

        Display(minorUnits, currency).ShouldBe(expected);
    }

    [Theory]
    [InlineData(long.MaxValue, "92,233,720,368,547,758.07\u00a0z\u0142")]
    [InlineData(long.MinValue, "-92,233,720,368,547,758.08\u00a0z\u0142")]
    public void ExtremeAmount_displayed_losesNoPrecision(long minorUnits, string expected) =>
        Display(minorUnits, "PLN").ShouldBe(expected);

    [Fact]
    public void UnknownCurrency_displayed_showsItsCode() =>
        Display(100, "USD").ShouldBe("1.00\u00a0USD");

    [Theory]
    [InlineData("en", 100_000, "1,000\u00a0z\u0142")]
    [InlineData("pl", 100_000, "1\u00a0000\u00a0z\u0142")]
    [InlineData("en", 100_050, "1,000.50\u00a0z\u0142")]
    public void ShortAmount_formatted_dropsOnlyZeroDecimals(string language, long minorUnits, string expected)
    {
        UseLanguage(language);

        MoneyDisplay.FormatShort(minorUnits, "PLN").ShouldBe(expected);
    }

    private string Display(long minorUnits, string currency) =>
        Render<MoneyDisplay>(parameters => parameters
            .Add(money => money.MinorUnits, minorUnits)
            .Add(money => money.Currency, currency)).Find("span").TextContent;
}
