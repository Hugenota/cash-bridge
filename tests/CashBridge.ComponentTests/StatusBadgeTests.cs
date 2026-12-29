using AngleSharp.Dom;
using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

public sealed class StatusBadgeTests : UiTestContext
{
    [Theory]
    [InlineData("en", TransactionStatus.Completed, "Completed")]
    [InlineData("pl", TransactionStatus.Completed, "Zako\u0144czona")]
    [InlineData("en", TransactionStatus.DispenseUnknown, "Dispense result unknown")]
    [InlineData("pl", TransactionStatus.DispenseUnknown, "Nieznany wynik wyp\u0142aty")]
    public void Status_displayed_isTranslated(string language, TransactionStatus status, string expected)
    {
        UseLanguage(language);

        Badge(status).TextContent.Trim().ShouldBe(expected);
    }

    // A missing report is not a failure, so it must never look like one.
    [Theory]
    [InlineData(TransactionStatus.Completed, "rz-badge-success")]
    [InlineData(TransactionStatus.Dispensing, "rz-badge-info")]
    [InlineData(TransactionStatus.Declined, "rz-badge-danger")]
    [InlineData(TransactionStatus.Reversed, "rz-badge-base")]
    [InlineData(TransactionStatus.DispenseUnknown, "rz-badge-warning")]
    [InlineData(TransactionStatus.AcceptanceUnknown, "rz-badge-warning")]
    [InlineData(TransactionStatus.ReconciliationRequired, "rz-badge-warning")]
    public void Status_displayed_hasColorOfItsMeaning(TransactionStatus status, string expectedClass) =>
        Badge(status).ClassList.ShouldContain(expectedClass);

    private IElement Badge(TransactionStatus status) =>
        Render<StatusBadge>(parameters => parameters.Add(badge => badge.Status, status)).Find(".rz-badge");
}
