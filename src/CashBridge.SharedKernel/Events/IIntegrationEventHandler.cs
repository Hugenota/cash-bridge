namespace CashBridge.SharedKernel.Events;

/// <summary>
/// Reacts to an event in the transaction of its own module. The transaction is committed when the method returns and
/// rolled back when it throws. An event may be delivered again and in a different order, but a committed handler is
/// never repeated for the same event. Do not call the network here, because a database transaction is open.
/// </summary>
public interface IIntegrationEventHandler<in TEvent>
    where TEvent : class, IIntegrationEvent
{
    Task HandleAsync(TEvent integrationEvent, CancellationToken cancellationToken);
}
