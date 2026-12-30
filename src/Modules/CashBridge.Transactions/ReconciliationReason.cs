namespace CashBridge.Transactions;

/// <summary>Why a withdrawal needs a decision. The names are stored in the database.</summary>
internal enum ReconciliationReason
{
    /// <summary>The device took the command over and never reported. Its first report still answers the question.</summary>
    ReportMissing,

    /// <summary>The device reported more than was ordered, or another currency.</summary>
    ImpossibleResult,

    /// <summary>Two signed results cannot be true together.</summary>
    ContradictoryResult,

    /// <summary>The provider refused to capture or to release the funds.</summary>
    ProviderRejected,
}
