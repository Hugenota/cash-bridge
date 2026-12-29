using System.Text.Json;

namespace CashBridge.SharedKernel.Events;

internal static class EventSerializer
{
    // Missing data must fail loudly instead of becoming an empty identifier or null.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static string Serialize(IIntegrationEvent integrationEvent) =>
        JsonSerializer.Serialize(integrationEvent, integrationEvent.GetType(), Options);

    public static TEvent Deserialize<TEvent>(string payload)
        where TEvent : class, IIntegrationEvent =>
        JsonSerializer.Deserialize<TEvent>(payload, Options) ?? throw new JsonException("The event is empty.");
}
