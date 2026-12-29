using System.Text.Json;
using System.Text.Json.Serialization;

namespace CashBridge.SharedKernel.Json;

/// <summary>
/// Writes money as <c>{"minorUnits":50000,"currency":"PLN"}</c>. Both fields are required, regardless of the serializer options.
/// </summary>
public sealed class MoneyJsonConverter : JsonConverter<Money>
{
    public override Money Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var fields = JsonSerializer.Deserialize<Fields>(ref reader, options);

        return fields?.Currency is { } currency
            ? new Money(fields.MinorUnits, currency)
            : throw new JsonException("Money needs an amount and a currency.");
    }

    public override void Write(Utf8JsonWriter writer, Money value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, new Fields { MinorUnits = value.MinorUnits, Currency = value.Currency }, options);

    private sealed class Fields
    {
        [JsonPropertyName("minorUnits")]
        public required long MinorUnits { get; init; }

        [JsonPropertyName("currency")]
        public required Currency? Currency { get; init; }
    }
}
