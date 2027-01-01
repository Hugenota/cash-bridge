using Radzen;

namespace CashBridge.Ui;

/// <summary>
/// The look shared by all states with the same meaning. All have a light background. Only the states that need attention
/// also have a border and a bolder text, so they stand out among the usual ones.
/// </summary>
internal sealed record StatusAppearance(
    string Icon,
    BadgeStyle Badge,
    PointStyle Point,
    string? BadgeClass = null,
    string? PointClass = null)
{
    private static readonly StatusAppearance InProgress =
        new("schedule", BadgeStyle.Info, PointStyle.Info);

    private static readonly StatusAppearance Succeeded =
        new("check_circle", BadgeStyle.Success, PointStyle.Success);

    // The result is not known yet. This is not a failure, but someone may have to act.
    private static readonly StatusAppearance NeedsAttention =
        new("help", BadgeStyle.Warning, PointStyle.Warning, "status-attention");

    private static readonly StatusAppearance Refused =
        new("block", BadgeStyle.Danger, PointStyle.Danger);

    // Ended without moving money through the platform, or settled outside it. The colors come from ui.css, because the
    // built-in base style is nearly invisible on the page background.
    private static readonly StatusAppearance Closed =
        new("do_not_disturb_on", BadgeStyle.Base, PointStyle.Base, "status-closed", "status-closed-point");

    public static StatusAppearance Of(TransactionStatus status) => Of(ToneOf(status));

    public static ResultTone ToneOf(TransactionStatus status) => status switch
    {
        TransactionStatus.Completed => ResultTone.Success,
        TransactionStatus.Declined => ResultTone.Refused,
        TransactionStatus.DispenseUnknown or TransactionStatus.AcceptanceUnknown
            or TransactionStatus.ReconciliationRequired => ResultTone.Attention,
        TransactionStatus.Cancelled or TransactionStatus.Expired or TransactionStatus.Reversed
            or TransactionStatus.SettledManually => ResultTone.Closed,
        _ => ResultTone.Info,
    };

    public static StatusAppearance Of(ResultTone tone) => tone switch
    {
        ResultTone.Success => Succeeded,
        ResultTone.Attention => NeedsAttention,
        ResultTone.Refused => Refused,
        ResultTone.Closed => Closed,
        _ => InProgress,
    };
}
