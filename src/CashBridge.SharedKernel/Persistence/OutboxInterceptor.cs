using CashBridge.SharedKernel.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>Moves the events of saved aggregates to the outbox, so both are written in one transaction.</summary>
internal sealed class OutboxInterceptor(TimeProvider clock) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        AddMessages(eventData.Context!);

        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        AddMessages(eventData.Context!);

        return ValueTask.FromResult(result);
    }

    private void AddMessages(DbContext context)
    {
        var now = clock.GetUtcNow();
        var messages = context.ChangeTracker.Entries<AggregateRoot>()
            .SelectMany(entry => entry.Entity.TakeEvents())
            .Select(integrationEvent => new OutboxMessage
            {
                Id = Guid.CreateVersion7(),
                EventName = NameOf(integrationEvent, context),
                Payload = EventSerializer.Serialize(integrationEvent),
                OccurredAt = now,
                NextAttemptAt = now,
            })
            .ToList();

        context.AddRange(messages);
    }

    /// <summary>The dispatcher knows only the events of its own module, so it could never finish a foreign one.</summary>
    private static string NameOf(IIntegrationEvent integrationEvent, DbContext context)
    {
        var type = integrationEvent.GetType();

        return type.Assembly == context.GetType().Assembly
            ? EventName.Of(type)
            : throw new InvalidOperationException($"{context.GetType()} cannot publish {type}, an event of another module.");
    }
}
