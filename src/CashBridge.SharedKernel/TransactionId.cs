namespace CashBridge.SharedKernel;

/// <summary>Identifies a withdrawal or a deposit.</summary>
public readonly record struct TransactionId(Guid Value) : IEntityId<TransactionId>
{
    public static TransactionId New() => new(Guid.CreateVersion7());

    public static TransactionId From(Guid value) => new(value);
}
