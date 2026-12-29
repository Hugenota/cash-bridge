using CashBridge.SharedKernel.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>Delivers the events of one module to the handlers of all modules, at least once.</summary>
internal sealed partial class OutboxDispatcher<TContext>(
    IServiceScopeFactory scopes,
    IEnumerable<IntegrationEventSubscription> subscriptions,
    TimeProvider clock,
    ILogger<OutboxDispatcher<TContext>> logger)
    where TContext : ModuleDbContext
{
    private const int BatchSize = 20;

    private readonly ILookup<string, IntegrationEventSubscription> _subscriptions = subscriptions.ToLookup(s => s.EventName);

    /// <summary>A module publishes only events declared in its own assembly.</summary>
    private readonly HashSet<string> _knownEvents = EventName.AllIn(typeof(TContext).Assembly);

    /// <summary>
    /// Processes one batch and returns its size. The rows stay locked until the end, so another instance skips them.
    /// If the process stops earlier, the locks disappear, the events are delivered again, and the inbox drops duplicates.
    /// </summary>
    public async Task<int> DispatchBatchAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var table = context.Model.FindEntityType(typeof(OutboxMessage))!.GetSchemaQualifiedTableName();
        var dueMessages = $$"""
            SELECT * FROM {{table}}
            WHERE status = 'Pending' AND next_attempt_at <= {0}
            ORDER BY next_attempt_at
            LIMIT {1}
            FOR UPDATE SKIP LOCKED
            """;
        var messages = await context.Set<OutboxMessage>()
            .FromSqlRaw(dueMessages, clock.GetUtcNow(), BatchSize)
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            await DeliverAsync(message, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return messages.Count;
    }

    private async Task DeliverAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        if (!_knownEvents.Contains(message.EventName))
        {
            // A damaged row, or an event of a newer version during a deployment. Retried, so that version can handle it.
            failure = new UnknownEventException();
            LogEventUnknown(message.EventName, message.Id, message.Attempts + 1);
        }

        foreach (var subscription in _subscriptions[message.EventName])
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await subscription.DeliverAsync(scope.ServiceProvider, message, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failure = exception;
                LogHandlerFailed(exception, message.EventName, message.Id, message.Attempts + 1);
            }
        }

        if (failure is null)
        {
            message.MarkProcessed(clock.GetUtcNow());

            return;
        }

        message.MarkFailed(failure, clock.GetUtcNow());
        if (message.Status == OutboxStatus.Dead)
        {
            LogMessageDead(message.EventName, message.Id, message.Attempts);
        }
    }

    [LoggerMessage(LogLevel.Warning, "{EventName} {EventId} is unknown to this version, attempt {Attempt}.")]
    private partial void LogEventUnknown(string eventName, Guid eventId, int attempt);

    [LoggerMessage(LogLevel.Warning, "Handling of {EventName} {EventId} failed on attempt {Attempt}.")]
    private partial void LogHandlerFailed(Exception exception, string eventName, Guid eventId, int attempt);

    [LoggerMessage(LogLevel.Error, "{EventName} {EventId} is dead after {Attempts} attempts and needs a manual decision.")]
    private partial void LogMessageDead(string eventName, Guid eventId, int attempts);
}

/// <summary>Only its name matters: it is stored as the last error of the message.</summary>
internal sealed class UnknownEventException : Exception;
