using Bunit;
using CashBridge.Ui;
using CashBridge.Ui.Components;

namespace CashBridge.ComponentTests;

/// <summary>Compares the library with the states of the withdrawal and deposit diagrams, listed here independently.</summary>
public sealed class PlannedStatusTests : UiTestContext
{
    private static readonly string[] Withdrawal =
    [
        "AwaitingAuthorization", "Authorized", "Dispensing", "DispenseUnknown", "Capturing", "Reversing", "Completed",
        "Reversed", "Declined", "Cancelled", "Expired", "ReconciliationRequired", "SettledManually",
    ];

    private static readonly string[] Deposit =
    [
        "AwaitingDestination", "AwaitingCash", "Accepting", "AcceptanceUnknown", "Crediting", "Completed", "Declined",
        "Cancelled", "Expired", "ReconciliationRequired", "SettledManually",
    ];

    [Fact]
    public void Statuses_comparedWithBothDiagrams_areTheSame() =>
        Enum.GetNames<TransactionStatus>().ShouldBe(Withdrawal.Union(Deposit), ignoreOrder: true);

    [Theory]
    [InlineData("en")]
    [InlineData("pl")]
    public void EveryStatus_displayed_hasItsOwnText(string language)
    {
        UseLanguage(language);

        var texts = Enum.GetValues<TransactionStatus>().Select(status => Badge(status).QuerySelector(".status-text")!.TextContent).ToList();

        texts.ShouldBeUnique();
        texts.ShouldAllBe(text => text.Length > 0 && !text.Contains("Status_"));
    }

    [Fact]
    public void EveryStatus_displayed_onlyDeclinedLooksLikeFailureAndOnlyCompletedLikeSuccess()
    {
        StatusesWith("rz-badge-danger").ShouldBe([TransactionStatus.Declined]);
        StatusesWith("rz-badge-success").ShouldBe([TransactionStatus.Completed]);
    }

    // The name of the icon is text, so without the attribute a screen reader would say "help Unknown result".
    [Fact]
    public void EveryStatus_displayed_hidesIconFromScreenReaders()
    {
        foreach (var status in Enum.GetValues<TransactionStatus>())
        {
            var icon = Badge(status).QuerySelector(".rzi");

            icon.ShouldNotBeNull();
            icon.GetAttribute("aria-hidden").ShouldBe("true");
        }
    }

    private IEnumerable<TransactionStatus> StatusesWith(string cssClass) =>
        Enum.GetValues<TransactionStatus>().Where(status => Badge(status).ClassList.Contains(cssClass));

    private AngleSharp.Dom.IElement Badge(TransactionStatus status) =>
        Render<StatusBadge>(parameters => parameters.Add(badge => badge.Status, status)).Find(".rz-badge");
}
