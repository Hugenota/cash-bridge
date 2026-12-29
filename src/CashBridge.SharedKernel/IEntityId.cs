namespace CashBridge.SharedKernel;

/// <summary>A strongly typed identifier, so the compiler rejects an identifier of another entity.</summary>
public interface IEntityId<TSelf>
    where TSelf : struct, IEntityId<TSelf>
{
    Guid Value { get; }

    static abstract TSelf From(Guid value);
}
