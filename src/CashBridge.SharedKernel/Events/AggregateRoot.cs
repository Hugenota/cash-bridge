namespace CashBridge.SharedKernel.Events;

/// <summary>An entity whose events are saved to the outbox together with its state.</summary>
public abstract class AggregateRoot
{
    private readonly List<IIntegrationEvent> _events = [];

    protected void Raise(IIntegrationEvent integrationEvent) => _events.Add(integrationEvent);

    internal IReadOnlyList<IIntegrationEvent> TakeEvents()
    {
        IIntegrationEvent[] events = [.. _events];
        _events.Clear();

        return events;
    }
}
