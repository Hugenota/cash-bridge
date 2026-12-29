namespace CashBridge.SharedKernel.Events;

/// <summary>
/// The permanent name of an event handler in the inbox, for example <c>transactions.create_claimed_withdrawal</c>.
/// It is independent of the class name, so renaming a class does not repeat the effects of handled events.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EventHandlerNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}
