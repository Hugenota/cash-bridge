using System.Reflection;

namespace CashBridge.SharedKernel.Events;

internal static class EventName
{
    public static string Of(Type eventType) =>
        eventType.GetCustomAttribute<EventNameAttribute>()?.Name
        ?? throw new InvalidOperationException($"{eventType} has no {nameof(EventNameAttribute)}.");
}
