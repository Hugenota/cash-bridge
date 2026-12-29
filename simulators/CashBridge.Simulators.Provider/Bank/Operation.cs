namespace CashBridge.Simulators.Provider.Bank;

/// <summary>
/// What CashBridge asked for: <c>capture</c>, <c>release</c> or <c>credit</c>. The target is a hold or, for a credit,
/// an account. A release has no amount. Two requests are the same operation when all these fields are equal.
/// </summary>
internal sealed record OperationOrder(string Type, string Target, long? Amount, string? Currency);

/// <summary>An operation with its final result. It is written once and never changed.</summary>
internal sealed class Operation
{
    private Operation()
    {
    }

    /// <summary>Chosen by CashBridge.</summary>
    public Guid Id { get; private init; }

    public OperationOrder Order { get; private init; } = null!;

    /// <summary>Null when the operation was performed.</summary>
    public string? RejectionCode { get; private init; }

    public DateTimeOffset CreatedAt { get; private init; }

    public static Operation Record(Guid id, OperationOrder order, string? rejectionCode, DateTimeOffset now) =>
        new() { Id = id, Order = order, RejectionCode = rejectionCode, CreatedAt = now };
}
