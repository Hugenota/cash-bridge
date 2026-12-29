using System.Text.Json;
using System.Text.Json.Serialization;

namespace CashBridge.SharedKernel.Json;

/// <summary>Writes an identifier as a plain UUID string. An empty UUID is rejected, because it means missing data.</summary>
public sealed class EntityIdJsonConverter<TId> : JsonConverter<TId>
    where TId : struct, IEntityId<TId>
{
    public override TId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetGuid();

        return value != Guid.Empty ? TId.From(value) : throw new JsonException("An identifier cannot be empty.");
    }

    public override void Write(Utf8JsonWriter writer, TId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value != Guid.Empty ? value.Value : throw new JsonException("An identifier cannot be empty."));
}
