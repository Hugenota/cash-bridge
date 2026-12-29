using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.IntegrationTests.SharedKernel;

/// <summary>Uses identifiers and money the way modules will: as keys, relations, filters, and updated values.</summary>
public sealed class PersistenceQueryTests(PostgresFixture postgres) : ApiTest(postgres), IAsyncLifetime
{
    private DbContextOptions<ProbeContext> Options { get; } =
        new DbContextOptionsBuilder<ProbeContext>().UseNpgsql(postgres.ConnectionString).Options;

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await InitializeAsync();
        await using var context = new ProbeContext(Options);
        await context.Database.ExecuteSqlRawAsync("DROP SCHEMA IF EXISTS query_probe CASCADE", CancellationToken);
        await context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript(), CancellationToken);
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await using (var context = new ProbeContext(Options))
        {
            await context.Database.ExecuteSqlRawAsync("DROP SCHEMA IF EXISTS query_probe CASCADE", CancellationToken.None);
        }

        await DisposeAsync();
    }

    [Fact]
    public async Task RelatedEntities_queriedByTypedKey_areJoined()
    {
        var parent = await SaveAsync(new Money(500, Currency.PLN));
        await using var context = new ProbeContext(Options);
        context.Add(new Child { Id = SessionId.New(), ParentId = parent });
        await context.SaveChangesAsync(CancellationToken);
        context.ChangeTracker.Clear();

        var loaded = await context.Parents.Include(p => p.Children).SingleAsync(p => p.Id == parent, CancellationToken);

        loaded.Children.ShouldHaveSingleItem().ParentId.ShouldBe(parent);
    }

    [Fact]
    public async Task UnknownTypedKey_referenced_isRejectedByForeignKey()
    {
        await using var context = new ProbeContext(Options);
        context.Add(new Child { Id = SessionId.New(), ParentId = TransactionId.New() });

        await Should.ThrowAsync<DbUpdateException>(() => context.SaveChangesAsync(CancellationToken));
    }

    [Fact]
    public async Task OptionalId_filtered_distinguishesMissingFromPresent()
    {
        var device = DeviceId.New();
        var withDevice = await SaveAsync(new Money(1, Currency.PLN), device);
        var withoutDevice = await SaveAsync(new Money(1, Currency.PLN));
        await using var context = new ProbeContext(Options);

        (await context.Parents.SingleAsync(p => p.Device == device, CancellationToken)).Id.ShouldBe(withDevice);
        (await context.Parents.SingleAsync(p => p.Device == null, CancellationToken)).Id.ShouldBe(withoutDevice);
    }

    [Fact]
    public async Task IdList_filtered_returnsOnlyListedRows()
    {
        TransactionId[] wanted = [await SaveAsync(new Money(1, Currency.PLN)), await SaveAsync(new Money(2, Currency.PLN))];
        await SaveAsync(new Money(3, Currency.PLN));
        await using var context = new ProbeContext(Options);

        var found = await context.Parents.Where(p => wanted.Contains(p.Id)).Select(p => p.Id).ToListAsync(CancellationToken);

        found.ShouldBe(wanted, ignoreOrder: true);
    }

    [Fact]
    public async Task Amounts_filteredAndSummedInDatabase_respectCurrency()
    {
        await SaveAsync(new Money(100, Currency.PLN));
        await SaveAsync(new Money(250, Currency.PLN));
        await SaveAsync(new Money(9_999, Currency.EUR));
        await using var context = new ProbeContext(Options);
        var pln = context.Parents.Where(p => p.Amount.Currency == Currency.PLN);

        (await pln.SumAsync(p => p.Amount.MinorUnits, CancellationToken)).ShouldBe(350);
        (await pln.CountAsync(p => p.Amount.MinorUnits > 100, CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task WholeMoney_comparedInDatabase_matchesAmountAndCurrency()
    {
        var expected = new Money(100, Currency.PLN);
        var id = await SaveAsync(expected);
        await SaveAsync(new Money(100, Currency.EUR));
        await using var context = new ProbeContext(Options);

        (await context.Parents.SingleAsync(p => p.Amount == expected, CancellationToken)).Id.ShouldBe(id);
    }

    [Fact]
    public async Task Money_replacedOnTrackedEntity_isUpdated()
    {
        var id = await SaveAsync(new Money(100, Currency.PLN));
        await using (var context = new ProbeContext(Options))
        {
            var parent = await context.Parents.SingleAsync(p => p.Id == id, CancellationToken);
            parent.Amount += new Money(50, Currency.PLN);
            parent.Dispensed = new Money(0, Currency.EUR);
            await context.SaveChangesAsync(CancellationToken);
        }

        await using (var context = new ProbeContext(Options))
        {
            var parent = await context.Parents.SingleAsync(p => p.Id == id, CancellationToken);
            parent.Amount.ShouldBe(new Money(150, Currency.PLN));
            parent.Dispensed.ShouldBe(new Money(0, Currency.EUR));
            parent.Dispensed = null;
            await context.SaveChangesAsync(CancellationToken);
        }

        await using (var context = new ProbeContext(Options))
        {
            (await context.Parents.SingleAsync(p => p.Id == id, CancellationToken)).Dispensed.ShouldBeNull();
        }
    }

    [Fact]
    public async Task MoneyWithoutCurrency_saved_isRejected()
    {
        await using var context = new ProbeContext(Options);

        await Should.ThrowAsync<Exception>(async () =>
        {
            context.Add(new Parent { Id = TransactionId.New(), Amount = default });
            await context.SaveChangesAsync(CancellationToken);
        });

        await using var verification = new ProbeContext(Options);
        (await verification.Parents.CountAsync(CancellationToken)).ShouldBe(0);
    }

    private async Task<TransactionId> SaveAsync(Money amount, DeviceId? device = null)
    {
        await using var context = new ProbeContext(Options);
        var parent = new Parent { Id = TransactionId.New(), Amount = amount, Device = device };
        context.Add(parent);
        await context.SaveChangesAsync(CancellationToken);

        return parent.Id;
    }

    private sealed class Parent
    {
        public required TransactionId Id { get; init; }

        public DeviceId? Device { get; init; }

        public required Money Amount { get; set; }

        public Money? Dispensed { get; set; }

        public List<Child> Children { get; } = [];
    }

    private sealed class Child
    {
        public required SessionId Id { get; init; }

        public required TransactionId ParentId { get; init; }
    }

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        public DbSet<Parent> Parents => Set<Parent>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
            configurationBuilder.AddSharedKernelTypes();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("query_probe");
            modelBuilder.Entity<Child>().HasOne<Parent>().WithMany(p => p.Children).HasForeignKey(c => c.ParentId);
        }
    }
}
