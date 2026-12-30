using CashBridge.Ui;

namespace CashBridge.BackOffice.Transactions;

/// <summary>The groups of states behind the number tiles. Every state of a withdrawal is in exactly one of them.</summary>
public enum StatusGroup
{
    All,
    Attention,
    InProgress,
    Completed,
    NoPayout,
}

public static class StatusGroups
{
    public static StatusGroup Of(TransactionStatus status) => status switch
    {
        TransactionStatus.DispenseUnknown or TransactionStatus.ReconciliationRequired => StatusGroup.Attention,
        TransactionStatus.Completed or TransactionStatus.SettledManually => StatusGroup.Completed,
        TransactionStatus.Declined or TransactionStatus.Cancelled or TransactionStatus.Expired
            or TransactionStatus.Reversed => StatusGroup.NoPayout,
        _ => StatusGroup.InProgress,
    };

    /// <summary>The states that the API is asked for.</summary>
    public static IReadOnlyList<TransactionStatus> StatusesOf(StatusGroup group) => group switch
    {
        StatusGroup.Attention => [TransactionStatus.DispenseUnknown, TransactionStatus.ReconciliationRequired],
        StatusGroup.InProgress =>
        [
            TransactionStatus.AwaitingAuthorization, TransactionStatus.Authorized, TransactionStatus.Dispensing,
            TransactionStatus.Capturing, TransactionStatus.Reversing,
        ],
        // SettledManually joins them when the API begins to know it. Until then the API refuses the name.
        StatusGroup.Completed => [TransactionStatus.Completed],
        StatusGroup.NoPayout =>
            [TransactionStatus.Declined, TransactionStatus.Cancelled, TransactionStatus.Expired, TransactionStatus.Reversed],
        _ => [],
    };
}
