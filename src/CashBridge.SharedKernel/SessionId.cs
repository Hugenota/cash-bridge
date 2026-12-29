using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Json;

namespace CashBridge.SharedKernel;

/// <summary>Identifies a QR session.</summary>
[JsonConverter(typeof(EntityIdJsonConverter<SessionId>))]
public readonly record struct SessionId(Guid Value) : IEntityId<SessionId>
{
    public static SessionId New() => new(Guid.CreateVersion7());

    public static SessionId From(Guid value) => new(value);
}
