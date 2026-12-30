using System.Text.Json;

namespace CashBridge.Devices;

/// <summary>Reads what a device has signed. Call it only after the signature has been verified.</summary>
internal static class SignedJson
{
    /// <summary>Entries are kept forever, and a real one has a few hundred bytes.</summary>
    public const int MaxLength = 8192;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Two amounts in one entry could mean one thing here and another to whoever reads the proof later.
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>Returns null when the bytes are not a complete entry.</summary>
    public static T? Read<T>(byte[] bytes)
        where T : class
    {
        if (bytes.Length > MaxLength)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(bytes, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The bytes of a base64 text, or null.</summary>
    public static byte[]? Decode(string text)
    {
        var bytes = new byte[text.Length];

        return Convert.TryFromBase64String(text, bytes, out var length) ? bytes[..length] : null;
    }
}

/// <summary>
/// The statement of a device that it does not trust its own journal from this entry. It has no number, so it can never pass for
/// an entry, and no entry has this type.
/// </summary>
internal sealed record JournalReport(string Type, Guid DeviceId, long BrokenFrom)
{
    public const string TypeName = "JournalBroken";

    public static JournalReport? Read(byte[] bytes) =>
        SignedJson.Read<JournalReport>(bytes) is { Type: TypeName, BrokenFrom: > 0 } report ? report : null;
}

/// <summary>What every entry of a journal has. A type that the server does not know is stored without a further look.</summary>
internal sealed record JournalEntryHeader(long Sequence, string PreviousHash, string Type, Guid? DeviceId = null, Guid? CommandId = null)
{
    public const int MaxTypeLength = 40;

    public static JournalEntryHeader? Read(byte[] bytes) =>
        SignedJson.Read<JournalEntryHeader>(bytes) is { Sequence: > 0, Type.Length: > 0 and <= MaxTypeLength } header
        // The database cannot store the character zero, and no real type has any other of its kind.
        && !header.Type.Any(char.IsControl)
            ? header
            : null;
}
