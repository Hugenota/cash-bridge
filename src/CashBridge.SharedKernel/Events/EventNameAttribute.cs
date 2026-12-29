namespace CashBridge.SharedKernel.Events;

/// <summary>
/// The permanent name of an event in the database, for example <c>transactions.authorized</c>. It is independent of
/// the class name, so renaming a class does not lose stored events.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EventNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}
