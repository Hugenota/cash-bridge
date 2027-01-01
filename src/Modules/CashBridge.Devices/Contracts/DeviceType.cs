using System.Text.Json.Serialization;
using CashBridge.SharedKernel.Http;

namespace CashBridge.Devices.Contracts;

/// <summary>For people only. What a device can do is decided by <see cref="DeviceCapabilities"/>.</summary>
[JsonConverter(typeof(StrictEnumConverter<DeviceType>))]
public enum DeviceType
{
    Atm,
    Kiosk,
    Terminal,
}
