using System.Text.Json;
using System.Text.Json.Serialization;

namespace CashBridge.SharedKernel.Json;

/// <summary>Writes a currency as its ISO 4217 code.</summary>
public sealed class CurrencyJsonConverter : JsonConverter<Currency>
{
    public override Currency Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var result = Currency.FromCode(reader.GetString());

        return result.IsSuccess ? result.Value : throw new JsonException(result.Error.Message);
    }

    public override void Write(Utf8JsonWriter writer, Currency value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Code);
}
