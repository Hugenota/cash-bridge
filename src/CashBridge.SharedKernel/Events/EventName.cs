using System.Reflection;

namespace CashBridge.SharedKernel.Events;

internal static class EventName
{
    public static string Of(Type eventType) =>
        eventType.GetCustomAttribute<EventNameAttribute>()?.Name
        ?? throw new InvalidOperationException($"{eventType} has no {nameof(EventNameAttribute)}.");

    /// <summary>The names of all events declared in an assembly.</summary>
    public static HashSet<string> AllIn(Assembly assembly) =>
        [.. assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IIntegrationEvent)))
            .Select(Of)];
}
