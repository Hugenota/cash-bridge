using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel.Events;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.SharedKernel;

/// <summary>Failures around the outbox: lost connections, damaged rows, and handlers that hide errors.</summary>
public sealed class OutboxFailureTests(PostgresFixture postgres) : MessagingTest(postgres)
{
    [Fact]
    public async Task Connections_killedAfterFirstHandlerCommitted_everyEffectHappensOnce()
    {
        await using var services = Start(both =>
        {
            both.AddIntegrationEventHandler<BillingContext, OrderPlaced, CreateReceipt>();
            AddInvoiceHandler(both);
        });
        var orderId = await PlaceOrderAsync(services);
        Behavior.AfterWrite = _ => ExecuteAsync(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()");

        await Should.ThrowAsync<Exception>(() => DispatchAsync(services));
        (await InvoicedOrdersAsync(services, "receipt")).ShouldBe([orderId]);
        (await InvoicedOrdersAsync(services)).ShouldBeEmpty();

        Behavior.AfterWrite = _ => Task.CompletedTask;
        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services, "receipt")).ShouldBe([orderId]);
        (await InvoicedOrdersAsync(services)).ShouldBe([orderId]);
        (await MessageAsync(services)).Status.ShouldBe(OutboxStatus.Processed);
    }

    [Fact]
    public async Task Save_failsAndIsRepeated_storesTheEventOnce()
    {
        await using var services = Start();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        context.Add(Order.Place());

        await ExecuteAsync("ALTER TABLE probe_orders.orders RENAME TO hidden");
        await Should.ThrowAsync<DbUpdateException>(() => context.SaveChangesAsync(CancellationToken));
        await ExecuteAsync("ALTER TABLE probe_orders.hidden RENAME TO orders");
        await context.SaveChangesAsync(CancellationToken);
        await context.SaveChangesAsync(CancellationToken);

        (await MessageAsync(services)).EventName.ShouldBe("orders.placed");
    }

    [Fact]
    public async Task Handler_hidesDatabaseError_eventIsNotLost()
    {
        await using var services = Start(handlers =>
            handlers.AddIntegrationEventHandler<BillingContext, OrderPlaced, HideDatabaseError>());
        await PlaceOrderAsync(services);

        await DispatchAsync(services);

        // PostgreSQL rolls the whole transaction back, so the invoice does not exist and the event must stay.
        (await InvoicedOrdersAsync(services)).ShouldBeEmpty();
        (await MessageAsync(services)).Status.ShouldBe(OutboxStatus.Pending);
    }

    [Theory]
    [InlineData("""{"orderId":"not-a-uuid"}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task Payload_damaged_isRetriedAndDoesNotStopOthers(string payload)
    {
        await using var services = Start();
        await PlaceOrderAsync(services);
        await ExecuteAsync($"UPDATE probe_orders.outbox_messages SET payload = '{payload}'");
        var healthy = await PlaceOrderAsync(services);

        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services)).ShouldBe([healthy]);
        var statuses = await QueryAsync<OrdersContext, List<OutboxStatus>>(services, context =>
            context.Set<OutboxMessage>().OrderBy(message => message.Id).Select(message => message.Status).ToListAsync(CancellationToken));
        statuses.ShouldBe([OutboxStatus.Pending, OutboxStatus.Processed]);
    }

    [Theory]
    [InlineData("orders.unknown")]
    [InlineData("System.Diagnostics.Process, System.Diagnostics.Process")]
    public async Task EventName_unknown_createsNothingAndIsReported(string name)
    {
        await using var services = Start();
        await PlaceOrderAsync(services);
        await ExecuteAsync($"UPDATE probe_orders.outbox_messages SET event_name = '{name}'");

        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services)).ShouldBeEmpty();
        var message = await MessageAsync(services);
        Logs.Entries.ShouldContain(
            entry => entry.Level >= LogLevel.Warning && entry.Text.Contains(message.Id.ToString()),
            "an event nobody knows must leave a trace");
    }

    [Fact]
    public async Task DeadEvents_moreThanOneBatch_doNotBlockLaterOnes()
    {
        await using var services = Start();
        for (var i = 0; i < 25; i++)
        {
            await PlaceOrderAsync(services);
        }

        Behavior.AfterWrite = _ => throw new InvalidOperationException("broken");
        for (var attempt = 0; attempt < 10; attempt++)
        {
            while (await DispatchAsync(services) > 0)
            {
            }

            Clock.Advance(TimeSpan.FromHours(1));
        }

        Behavior.AfterWrite = _ => Task.CompletedTask;
        var healthy = await PlaceOrderAsync(services);
        (await DispatchAsync(services)).ShouldBe(1);

        (await InvoicedOrdersAsync(services)).ShouldBe([healthy]);
        Logs.Entries.Count(entry => entry.Level == LogLevel.Error).ShouldBe(25);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}

/// <summary>Continues after a failed statement, as if it did not matter.</summary>
[EventHandlerName("billing.hide_database_error")]
public sealed class HideDatabaseError(BillingContext context) : IIntegrationEventHandler<OrderPlaced>
{
    public async Task HandleAsync(OrderPlaced integrationEvent, CancellationToken cancellationToken)
    {
        context.Add(Invoice.Create(integrationEvent.OrderId, "invoice"));
        await context.SaveChangesAsync(cancellationToken);
        try
        {
            await context.Database.ExecuteSqlRawAsync("SELECT 1 / 0", cancellationToken);
        }
        catch (PostgresException)
        {
        }
    }
}
