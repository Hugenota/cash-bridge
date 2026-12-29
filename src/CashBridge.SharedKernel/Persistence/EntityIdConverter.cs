using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>Stores a strongly typed identifier as a plain UUID.</summary>
public sealed class EntityIdConverter<TId>() : ValueConverter<TId, Guid>(id => id.Value, value => FromGuid(value))
    where TId : struct, IEntityId<TId>
{
    // An expression tree cannot call a static abstract interface member directly.
    private static TId FromGuid(Guid value) => TId.From(value);
}
