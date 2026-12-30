using System.Text.Json;
using CashBridge.SharedKernel;

namespace CashBridge.Devices;

/// <summary>
/// The entry of the device's journal that says how much cash left the device. The journal may add fields that are not read
/// here. The time comes from the clock of the device, so it never decides about anything.
/// </summary>
internal sealed record DispenseResultEntry(
    long Sequence,
    string Type,
    Guid CommandId,
    TransactionId TransactionId,
    DeviceId DeviceId,
    Money Dispensed,
    DateTimeOffset OccurredAt)
{
    public const string TypeName = "DispenseResult";

    /// <summary>Entries are kept forever, and a real one has a few hundred bytes.</summary>
    private const int MaxLength = 8192;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Two amounts in one entry could mean one thing here and another to whoever reads the proof later.
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>Returns null when the bytes are not a complete entry. Call it only after the signature has been verified.</summary>
    public static DispenseResultEntry? Read(byte[] bytes)
    {
        if (bytes.Length > MaxLength)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<DispenseResultEntry>(bytes, Options) is
            { Sequence: > 0, Type: TypeName, Dispensed.MinorUnits: >= 0 } entry
                ? entry
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
