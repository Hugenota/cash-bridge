namespace CashBridge.Reconciliation;

/// <summary>The names are part of the Admin API and of the database.</summary>
internal enum CaseStatus
{
    /// <summary>Waits for a proposal.</summary>
    Open,

    /// <summary>Waits for another person to approve the proposal or to turn it down.</summary>
    Proposed,

    /// <summary>The approved decision is being carried out. It takes a moment.</summary>
    Approved,

    Closed,
}
