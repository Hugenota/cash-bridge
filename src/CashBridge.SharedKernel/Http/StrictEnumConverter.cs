using System.Text.Json.Serialization;

namespace CashBridge.SharedKernel.Http;

/// <summary>Reads and writes only the names. The standard converter also accepts any number, even one without a name.</summary>
public sealed class StrictEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(namingPolicy: null, allowIntegerValues: false)
    where TEnum : struct, Enum;
