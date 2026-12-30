using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Http;

namespace CashBridge.Transactions.Contracts;

/// <summary>What cannot be explained without a person. The names are part of the API, of the database and of events.</summary>
[JsonConverter(typeof(StrictEnumConverter<ReconciliationReason>))]
public enum ReconciliationReason
{
    /// <summary>The device took the command over and never reported a result. A late report still settles it.</summary>
    ReportMissing,

    /// <summary>The reported amount is negative, too high or in another currency.</summary>
    ImpossibleResult,

    /// <summary>Signed results that cannot be true together.</summary>
    ContradictoryResult,

    /// <summary>The device took notes back. Only a person can tell how much the customer has.</summary>
    CashRetracted,

    /// <summary>The provider refused to take the funds.</summary>
    CaptureRejected,

    /// <summary>The provider refused to release the hold.</summary>
    ReleaseRejected,

    /// <summary>The first result came after a person had decided, and says something else.</summary>
    LateResult,
}
