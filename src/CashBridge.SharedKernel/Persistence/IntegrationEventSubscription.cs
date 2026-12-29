using System.Reflection;
using CashBridge.SharedKernel.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>
/// One registered handler. The event type comes from the registration and never from the database.
/// </summary>
internal abstract class IntegrationEventSubscription(string eventName)
{
    public string EventName { get; } = eventName;

    public abstract Task DeliverAsync(IServiceProvider services, OutboxMessage message, CancellationToken cancellationToken);
}

internal sealed class IntegrationEventSubscription<TContext, TEvent, THandler>()
    : IntegrationEventSubscription(Events.EventName.Of(typeof(TEvent)))
    where TContext : ModuleDbContext
    where TEvent : class, IIntegrationEvent
    where THandler : class, IIntegrationEventHandler<TEvent>
{
    private readonly string _handlerName = typeof(THandler).GetCustomAttribute<EventHandlerNameAttribute>()?.Name
        ?? throw new InvalidOperationException($"{typeof(THandler)} has no {nameof(EventHandlerNameAttribute)}.");

    /// <summary>Runs the handler unless it has already processed this event. The inbox row and the effect are one transaction.</summary>
    public override async Task DeliverAsync(IServiceProvider services, OutboxMessage message, CancellationToken cancellationToken)
    {
        var context = services.GetRequiredService<TContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await context.Set<InboxMessage>().AnyAsync(m => m.EventId == message.Id && m.Handler == _handlerName, cancellationToken))
        {
            return;
        }

        // Saved before the handler runs, so the primary key also stops a concurrent delivery.
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        context.Add(new InboxMessage(message.Id, _handlerName, now));
        await context.SaveChangesAsync(cancellationToken);

        var handler = services.GetRequiredService<THandler>();
        await handler.HandleAsync(EventSerializer.Deserialize<TEvent>(message.Payload), cancellationToken);

        await context.SaveChangesAsync(cancellationToken);

        // When a statement has failed and the handler has hidden the error, PostgreSQL turns COMMIT into a silent
        // rollback. Any other statement is refused in that state, so this one reveals the problem.
        await context.Database.ExecuteSqlAsync($"SELECT 1", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
