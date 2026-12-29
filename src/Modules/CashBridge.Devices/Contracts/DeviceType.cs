using System.Text.Json.Serialization;

namespace CashBridge.Devices.Contracts;

/// <summary>For people only. What a device can do is decided by <see cref="DeviceCapabilities"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceType>))]
public enum DeviceType
{
    Atm,
    Kiosk,
    Terminal,
}
