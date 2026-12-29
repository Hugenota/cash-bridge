using System.Collections.Concurrent;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel.Events;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests.SharedKernel;

/// <summary>
/// Two small modules with their own schemas. "Orders" publishes an event and "Billing" handles it, so the tests use
/// messaging the way real modules do. Each <see cref="Start"/> is a separate process as far as memory is concerned.
/// </summary>
public abstract class MessagingTest(PostgresFixture postgres) : ApiTest(postgres), IAsyncLifetime
{
    protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));

    protected HandlerBehavior Behavior { get; } = new();

    protected RecordingLoggerProvider Logs { get; } = new();

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await InitializeAsync();
        await DropSchemasAsync();
        await using var services = Start();
        await using var scope = services.CreateAsyncScope();
        await CreateSchemaAsync(scope.ServiceProvider.GetRequiredService<OrdersContext>());
        await CreateSchemaAsync(scope.ServiceProvider.GetRequiredService<BillingContext>());
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await DropSchemasAsync();
        Logs.Dispose();
        await DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected ServiceProvider Start(Action<IServiceCollection>? addHandlers = null)
    {
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(Logs))
            .AddSingleton<TimeProvider>(Clock)
            .AddSingleton(Behavior)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection([new("ConnectionStrings:CashBridge", Postgres.ConnectionString)])
                .Build())
            .AddModuleDatabase<OrdersContext>(OrdersContext.Schema)
            .AddModuleDatabase<BillingContext>(BillingContext.Schema);
        (addHandlers ?? AddInvoiceHandler)(services);

        return services.BuildServiceProvider(validateScopes: true);
    }

    protected static void AddInvoiceHandler(IServiceCollection services) =>
        services.AddIntegrationEventHandler<BillingContext, OrderPlaced, CreateInvoice>();

    protected static async Task<Guid> PlaceOrderAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OrdersContext>();
        var order = Order.Place();
        context.Add(order);
        await context.SaveChangesAsync(CancellationToken);

        return order.Id;
    }

    protected static Task<int> DispatchAsync(ServiceProvider services) =>
        services.GetRequiredService<OutboxDispatcher<OrdersContext>>().DispatchBatchAsync(CancellationToken);

    protected static async Task<T> QueryAsync<TContext, T>(ServiceProvider services, Func<TContext, Task<T>> query)
        where TContext : notnull
    {
        await using var scope = services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<TContext>());
    }

    protected static Task<List<Guid>> InvoicedOrdersAsync(ServiceProvider services, string kind = "invoice") =>
        QueryAsync<BillingContext, List<Guid>>(services, context =>
            context.Invoices.Where(invoice => invoice.Kind == kind).Select(invoice => invoice.OrderId).ToListAsync(CancellationToken));

    internal static Task<OutboxMessage> MessageAsync(ServiceProvider services) =>
        QueryAsync<OrdersContext, OutboxMessage>(services, context =>
            context.Set<OutboxMessage>().AsNoTracking().SingleAsync(CancellationToken));

    private static Task<int> CreateSchemaAsync(DbContext context) =>
        context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript(), CancellationToken);

    private async Task DropSchemasAsync()
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS {OrdersContext.Schema}, {BillingContext.Schema} CASCADE";
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}

/// <summary>Lets a test decide what a handler does after it has written its own data.</summary>
public sealed class HandlerBehavior
{
    public Func<Guid, Task> AfterWrite { get; set; } = _ => Task.CompletedTask;
}

[EventName("orders.placed")]
public sealed record OrderPlaced(Guid OrderId) : IIntegrationEvent;

[EventName("billing.invoiced")]
public sealed record OrderInvoiced(Guid OrderId) : IIntegrationEvent;

public sealed class Order : AggregateRoot
{
    public Guid Id { get; private init; }

    public static Order Place()
    {
        var id = Guid.CreateVersion7();

        return PlaceWith(new OrderPlaced(id), id);
    }

    public static Order PlaceWith(IIntegrationEvent integrationEvent, Guid? id = null)
    {
        var order = new Order { Id = id ?? Guid.CreateVersion7() };
        order.Raise(integrationEvent);

        return order;
    }
}

public sealed class Invoice : AggregateRoot
{
    public Guid Id { get; private init; }

    public Guid OrderId { get; private init; }

    public string Kind { get; private init; } = "";

    public static Invoice Create(Guid orderId, string kind)
    {
        var invoice = new Invoice { Id = Guid.CreateVersion7(), OrderId = orderId, Kind = kind };
        invoice.Raise(new OrderInvoiced(orderId));

        return invoice;
    }
}

public sealed class OrdersContext(DbContextOptions<OrdersContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "probe_orders";

    public DbSet<Order> Orders => Set<Order>();
}

public sealed class BillingContext(DbContextOptions<BillingContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "probe_billing";

    // No unique index on purpose: a repeated effect must be visible as a second row.
    public DbSet<Invoice> Invoices => Set<Invoice>();
}

[EventHandlerName("billing.create_invoice")]
public sealed class CreateInvoice(BillingContext context, HandlerBehavior behavior) : IIntegrationEventHandler<OrderPlaced>
{
    public async Task HandleAsync(OrderPlaced integrationEvent, CancellationToken cancellationToken)
    {
        context.Add(Invoice.Create(integrationEvent.OrderId, "invoice"));
        await context.SaveChangesAsync(cancellationToken);
        await behavior.AfterWrite(integrationEvent.OrderId);
    }
}

/// <summary>Leaves saving to the infrastructure and never fails.</summary>
[EventHandlerName("billing.create_receipt")]
public sealed class CreateReceipt(BillingContext context) : IIntegrationEventHandler<OrderPlaced>
{
    public Task HandleAsync(OrderPlaced integrationEvent, CancellationToken cancellationToken)
    {
        context.Add(Invoice.Create(integrationEvent.OrderId, "receipt"));

        return Task.CompletedTask;
    }
}

public sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
{
    public ConcurrentQueue<(LogLevel Level, string Text)> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => this;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Enqueue((logLevel, formatter(state, exception)));

    public void Dispose()
    {
    }
}
