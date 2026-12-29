using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class CurrencyTests
{
    [Theory]
    [InlineData("PLN")]
    [InlineData("EUR")]
    public void SupportedCode_parsed_returnsCurrency(string code) => Currency.FromCode(code).Value.Code.ShouldBe(code);

    [Theory]
    [InlineData("USD")]
    [InlineData("pln")]
    [InlineData("PLN ")]
    [InlineData("")]
    [InlineData(null)]
    public void UnsupportedCode_parsed_isRefused(string? code) =>
        Currency.FromCode(code).Error.Code.ShouldBe("unsupported_currency");
}
