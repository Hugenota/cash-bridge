using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Json;

namespace CashBridge.SharedKernel;

/// <summary>Identifies a physical device.</summary>
[JsonConverter(typeof(EntityIdJsonConverter<DeviceId>))]
public readonly record struct DeviceId(Guid Value) : IEntityId<DeviceId>
{
    public static DeviceId New() => new(Guid.CreateVersion7());

    public static DeviceId From(Guid value) => new(value);
}
