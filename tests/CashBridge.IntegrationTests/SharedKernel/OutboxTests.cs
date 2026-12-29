using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Events;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.SharedKernel;

public sealed class OutboxTests(PostgresFixture postgres) : MessagingTest(postgres)
{
    [Fact]
    public async Task Aggregate_saved_storesItsEventOnce()
    {
        await using var services = Start();

        var orderId = await PlaceOrderAsync(services);

        var message = await MessageAsync(services);
        message.EventName.ShouldBe("orders.placed");
        EventSerializer.Deserialize<OrderPlaced>(message.Payload).OrderId.ShouldBe(orderId);
        message.Status.ShouldBe(OutboxStatus.Pending);
        message.OccurredAt.ShouldBe(Clock.GetUtcNow());
    }

    [Fact]
    public async Task Transaction_rolledBack_leavesNoEvent()
    {
        await using var services = Start();
        await using (var scope = services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<OrdersContext>();
            await using var transaction = await context.Database.BeginTransactionAsync(CancellationToken);
            context.Add(Order.Place());
            await context.SaveChangesAsync(CancellationToken);
            await transaction.RollbackAsync(CancellationToken);
        }

        (await QueryAsync<OrdersContext, int>(services, context => context.Orders.CountAsync(CancellationToken))).ShouldBe(0);
        (await DispatchAsync(services)).ShouldBe(0);
    }

    [Fact]
    public async Task ProcessStopped_betweenSaveAndDispatch_eventArrivesOnceAfterRestart()
    {
        Guid orderId;
        await using (var before = Start())
        {
            orderId = await PlaceOrderAsync(before);
        }

        await using var after = Start();
        (await DispatchAsync(after)).ShouldBe(1);
        (await DispatchAsync(after)).ShouldBe(0);

        (await InvoicedOrdersAsync(after)).ShouldBe([orderId]);
        (await MessageAsync(after)).Status.ShouldBe(OutboxStatus.Processed);
    }

    [Fact]
    public async Task ProcessStopped_afterHandlerCommitted_effectIsNotRepeated()
    {
        await using var services = Start(both =>
        {
            both.AddIntegrationEventHandler<BillingContext, OrderPlaced, CreateReceipt>();
            AddInvoiceHandler(both);
        });
        var orderId = await PlaceOrderAsync(services);
        using var shutdown = new CancellationTokenSource();
        Behavior.AfterWrite = async _ =>
        {
            await shutdown.CancelAsync();
            shutdown.Token.ThrowIfCancellationRequested();
        };

        var dispatcher = services.GetRequiredService<OutboxDispatcher<OrdersContext>>();
        await Should.ThrowAsync<OperationCanceledException>(() => dispatcher.DispatchBatchAsync(shutdown.Token));
        (await InvoicedOrdersAsync(services, "receipt")).ShouldBe([orderId]);
        (await InvoicedOrdersAsync(services)).ShouldBeEmpty();
        (await MessageAsync(services)).Attempts.ShouldBe(0);

        Behavior.AfterWrite = _ => Task.CompletedTask;
        (await DispatchAsync(services)).ShouldBe(1);

        (await InvoicedOrdersAsync(services, "receipt")).ShouldBe([orderId]);
        (await InvoicedOrdersAsync(services)).ShouldBe([orderId]);
    }

    [Fact]
    public async Task Handler_failsAfterPartialWork_leavesNothingAndSucceedsLater()
    {
        await using var services = Start();
        var orderId = await PlaceOrderAsync(services);
        Behavior.AfterWrite = _ => throw new InvalidOperationException("broken");

        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services)).ShouldBeEmpty();
        var failed = await MessageAsync(services);
        failed.Attempts.ShouldBe(1);
        failed.LastError.ShouldBe(nameof(InvalidOperationException));

        Behavior.AfterWrite = _ => Task.CompletedTask;
        Clock.Advance(TimeSpan.FromSeconds(2));
        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services)).ShouldBe([orderId]);
    }

    [Fact]
    public async Task OneOfTwoHandlers_fails_otherIsNotRepeated()
    {
        await using var services = Start(both =>
        {
            AddInvoiceHandler(both);
            both.AddIntegrationEventHandler<BillingContext, OrderPlaced, CreateReceipt>();
        });
        var orderId = await PlaceOrderAsync(services);
        Behavior.AfterWrite = _ => throw new InvalidOperationException("broken");
        await DispatchAsync(services);
        (await InvoicedOrdersAsync(services, "receipt")).ShouldBe([orderId]);

        Behavior.AfterWrite = _ => Task.CompletedTask;
        Clock.Advance(TimeSpan.FromSeconds(2));
        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services, "receipt")).ShouldBe([orderId]);
        (await InvoicedOrdersAsync(services)).ShouldBe([orderId]);
    }

    [Fact]
    public async Task Handler_keepsFailing_waitsLongerEachTimeAndDiesAfterTenAttempts()
    {
        await using var services = Start();
        await PlaceOrderAsync(services);
        Behavior.AfterWrite = _ => throw new InvalidOperationException("broken");

        for (var attempt = 1; attempt < 10; attempt++)
        {
            (await DispatchAsync(services)).ShouldBe(1);
            var delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
            (await MessageAsync(services)).Status.ShouldBe(OutboxStatus.Pending);

            Clock.Advance(delay - TimeSpan.FromSeconds(1));
            (await DispatchAsync(services)).ShouldBe(0, $"attempt {attempt} was repeated too early");
            Clock.Advance(TimeSpan.FromSeconds(1));
        }

        (await DispatchAsync(services)).ShouldBe(1);
        var message = await MessageAsync(services);
        message.Status.ShouldBe(OutboxStatus.Dead);
        message.Attempts.ShouldBe(10);
        Logs.Entries.ShouldContain(entry => entry.Level == LogLevel.Error && entry.Text.Contains(message.Id.ToString()));
        Clock.Advance(TimeSpan.FromDays(1));
        (await DispatchAsync(services)).ShouldBe(0);
    }

    [Fact]
    public async Task Worker_losesTheOutboxForAWhile_keepsRunningAndDelivers()
    {
        await using var services = Start();
        var orderId = await PlaceOrderAsync(services);
        var delivered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        Behavior.AfterWrite = id =>
        {
            delivered.TrySetResult(id);

            return Task.CompletedTask;
        };
        var worker = services.GetServices<IHostedService>().OfType<OutboxWorker<OrdersContext>>().Single();

        await ExecuteAsync("ALTER TABLE probe_orders.outbox_messages RENAME TO hidden");
        await worker.StartAsync(CancellationToken);
        await WaitUntilAsync(() => Logs.Entries.Any(entry => entry.Text == "The outbox could not be dispatched."));
        await ExecuteAsync("ALTER TABLE probe_orders.hidden RENAME TO outbox_messages");
        await WaitUntilAsync(() => delivered.Task.IsCompleted);
        await worker.StopAsync(CancellationToken);

        (await delivered.Task).ShouldBe(orderId);
    }

    [Fact]
    public async Task OneEvent_fails_othersAreDelivered()
    {
        await using var services = Start();
        var broken = await PlaceOrderAsync(services);
        var healthy = await PlaceOrderAsync(services);
        Behavior.AfterWrite = id => id == broken ? throw new InvalidOperationException("broken") : Task.CompletedTask;

        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services)).ShouldBe([healthy]);
    }

    [Fact]
    public async Task TwoDispatchers_runningTogether_shareTheWorkWithoutRepeating()
    {
        await using var first = Start();
        await using var second = Start();
        var orders = new List<Guid>();
        for (var i = 0; i < 40; i++)
        {
            orders.Add(await PlaceOrderAsync(first));
        }

        // Both batches are open at the same time, because each waits until the other one has started its work.
        var bothWorking = new Barrier(2);
        var waiting = 2;
        Behavior.AfterWrite = _ =>
            Interlocked.Decrement(ref waiting) >= 0
                ? Task.Run(() => bothWorking.SignalAndWait(TimeSpan.FromSeconds(10), CancellationToken).ShouldBeTrue())
                : Task.CompletedTask;
        var counts = await Task.WhenAll(DispatchAsync(first), DispatchAsync(second));

        counts.ShouldBe([20, 20]);
        (await InvoicedOrdersAsync(first)).ShouldBe(orders, ignoreOrder: true);
    }

    [Fact]
    public async Task EventWithoutHandlers_dispatched_isProcessed()
    {
        await using var services = Start(_ => { });
        await PlaceOrderAsync(services);

        (await DispatchAsync(services)).ShouldBe(1);

        (await MessageAsync(services)).Status.ShouldBe(OutboxStatus.Processed);
    }

    [Fact]
    public async Task EventUnknownToThisVersion_dispatched_waitsForAVersionThatKnowsIt()
    {
        await using var services = Start();
        var orderId = await PlaceOrderAsync(services);
        await RenameEventsAsync("orders.from_the_future");

        await DispatchAsync(services);

        var message = await MessageAsync(services);
        message.Status.ShouldBe(OutboxStatus.Pending);
        message.Attempts.ShouldBe(1);

        await RenameEventsAsync("orders.placed");
        Clock.Advance(TimeSpan.FromSeconds(2));
        await DispatchAsync(services);

        (await InvoicedOrdersAsync(services)).ShouldBe([orderId]);

        Task<int> RenameEventsAsync(string name) => QueryAsync<OrdersContext, int>(services, context =>
            context.Database.ExecuteSqlAsync($"UPDATE probe_orders.outbox_messages SET event_name = {name}", CancellationToken));
    }

    [Fact]
    public async Task Handler_finished_isRememberedByItsPermanentName()
    {
        await using var services = Start();
        await PlaceOrderAsync(services);

        await DispatchAsync(services);

        (await QueryAsync<BillingContext, InboxMessage>(services, context => context.Set<InboxMessage>().SingleAsync(CancellationToken)))
            .Handler.ShouldBe("billing.create_invoice");
    }

    [Fact]
    public async Task Handler_withoutPermanentName_isRejectedAtStart()
    {
        await using var services = Start(handlers => handlers.AddIntegrationEventHandler<BillingContext, OrderPlaced, NamelessHandler>());

        Should.Throw<InvalidOperationException>(() => services.GetRequiredService<OutboxDispatcher<OrdersContext>>())
            .Message.ShouldContain(nameof(NamelessHandler));
    }

    [Fact]
    public async Task Event_ofAnotherModule_cannotBePublished()
    {
        await using var services = Start();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        context.Add(Order.PlaceWith(new SessionClaimed(
            SessionId.New(), TransactionId.New(), DeviceId.New(), ParticipantId.New(), OperationType.Withdrawal, new Money(1, Currency.PLN), Clock.GetUtcNow())));

        (await Should.ThrowAsync<InvalidOperationException>(() => context.SaveChangesAsync(CancellationToken)))
            .Message.ShouldContain(nameof(SessionClaimed));
        (await QueryAsync<OrdersContext, int>(services, other => other.Orders.CountAsync(CancellationToken))).ShouldBe(0);
    }

    [Fact]
    public async Task Handler_changesAggregate_publishesItsEventFromItsOwnModule()
    {
        await using var services = Start();
        var orderId = await PlaceOrderAsync(services);

        await DispatchAsync(services);

        var published = await QueryAsync<BillingContext, OutboxMessage>(services, context =>
            context.Set<OutboxMessage>().SingleAsync(CancellationToken));
        published.EventName.ShouldBe("billing.invoiced");
        EventSerializer.Deserialize<OrderInvoiced>(published.Payload).OrderId.ShouldBe(orderId);
    }

    // Moves the test clock until the worker reacts. The real delay only gives its thread time to run.
    private async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20, CancellationToken);
        }

        condition().ShouldBeTrue();
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}

public sealed class NamelessHandler : IIntegrationEventHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced integrationEvent, CancellationToken cancellationToken) => Task.CompletedTask;
}
