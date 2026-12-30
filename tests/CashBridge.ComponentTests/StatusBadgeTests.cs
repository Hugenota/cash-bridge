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

        Badge(status).QuerySelector(".status-text")!.TextContent.ShouldBe(expected);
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

    // Every state has a light background. The ones that need attention also have a border. The icon repeats the meaning of the color.
    [Theory]
    [InlineData(TransactionStatus.Capturing, "rz-variant-flat", "schedule")]
    [InlineData(TransactionStatus.Completed, "rz-variant-flat", "check_circle")]
    [InlineData(TransactionStatus.DispenseUnknown, "status-attention", "help")]
    [InlineData(TransactionStatus.Declined, "rz-variant-flat", "block")]
    [InlineData(TransactionStatus.Expired, "status-closed", "do_not_disturb_on")]
    public void Status_displayed_hasEmphasisAndIconOfItsGroup(TransactionStatus status, string expectedClass, string icon)
    {
        var badge = Badge(status);

        badge.ClassList.ShouldContain(expectedClass);
        badge.ClassList.ShouldContain("rz-shade-lighter");
        badge.QuerySelector("[aria-hidden=true]")!.TextContent.ShouldBe(icon);
    }

    // The customer reads "Paid out", and the operator "Completed". The meaning and the look stay the same.
    [Fact]
    public void OwnText_given_replacesOnlyTheText()
    {
        var badge = Render<StatusBadge>(parameters => parameters
            .Add(status => status.Status, TransactionStatus.Completed)
            .Add(status => status.Text, "Paid out")).Find(".rz-badge");

        badge.QuerySelector(".status-text")!.TextContent.ShouldBe("Paid out");
        badge.ClassList.ShouldContain("rz-badge-success");
    }

    private IElement Badge(TransactionStatus status) =>
        Render<StatusBadge>(parameters => parameters.Add(badge => badge.Status, status)).Find(".rz-badge");
}
