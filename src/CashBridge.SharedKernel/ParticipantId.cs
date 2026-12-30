using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Json;

namespace CashBridge.SharedKernel;

/// <summary>Identifies an operator or a provider.</summary>
[JsonConverter(typeof(EntityIdJsonConverter<ParticipantId>))]
public readonly record struct ParticipantId(Guid Value) : IEntityId<ParticipantId>
{
    public static ParticipantId New() => new(Guid.CreateVersion7());

    public static ParticipantId From(Guid value) => new(value);
}
