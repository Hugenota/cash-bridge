using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.IntegrationTests.SharedKernel;

public sealed class PersistenceTests(PostgresFixture postgres) : ApiTest(postgres)
{
    [Fact]
    public async Task IdsAndMoney_savedAndLoaded_areUnchanged()
    {
        var saved = new Sample
        {
            Id = TransactionId.New(),
            Participant = ParticipantId.New(),
            Device = DeviceId.New(),
            Session = SessionId.New(),
            Requested = new Money(long.MaxValue, Currency.PLN),
            Dispensed = new Money(long.MinValue, Currency.EUR),
        };
        await WithTableAsync(async options =>
        {
            await using (var context = new SampleContext(options))
            {
                context.Add(saved);
                await context.SaveChangesAsync(CancellationToken);
            }

            await using (var context = new SampleContext(options))
            {
                var loaded = await context.Samples.SingleAsync(sample => sample.Id == saved.Id, CancellationToken);

                loaded.ShouldBeEquivalentTo(saved);
            }
        });
    }

    [Fact]
    public async Task OptionalMoney_missing_staysNull() => await WithTableAsync(async options =>
    {
        await using (var context = new SampleContext(options))
        {
            context.Add(new Sample { Id = TransactionId.New(), Requested = new Money(1, Currency.PLN) });
            await context.SaveChangesAsync(CancellationToken);
        }

        await using (var context = new SampleContext(options))
        {
            (await context.Samples.SingleAsync(CancellationToken)).Dispensed.ShouldBeNull();
        }
    });

    [Fact]
    public async Task Columns_created_useUuidBigintAndCurrencyCode() => await WithTableAsync(async options =>
    {
        await using var context = new SampleContext(options);

        var columns = await context.Database.SqlQueryRaw<string>("""
            SELECT column_name || ' ' || data_type || coalesce('(' || character_maximum_length || ')', '') AS "Value"
            FROM information_schema.columns WHERE table_schema = 'shared_kernel_probe'
            """).ToListAsync(CancellationToken);

        columns.ShouldContain("Id uuid");
        columns.ShouldContain("Device uuid");
        columns.ShouldContain("Requested_MinorUnits bigint");
        columns.ShouldContain("Requested_Currency character varying(3)");
    });

    [Fact]
    public async Task UnknownCurrencyInDatabase_loaded_throws() => await WithTableAsync(async options =>
    {
        await using var context = new SampleContext(options);
        context.Add(new Sample { Id = TransactionId.New(), Requested = new Money(1, Currency.PLN) });
        await context.SaveChangesAsync(CancellationToken);
        context.ChangeTracker.Clear();
        await context.Database.ExecuteSqlRawAsync(
            """UPDATE shared_kernel_probe."Samples" SET "Requested_Currency" = 'USD'""", CancellationToken);

        await Should.ThrowAsync<InvalidOperationException>(() => context.Samples.SingleAsync(CancellationToken));
    });

    private async Task WithTableAsync(Func<DbContextOptions<SampleContext>, Task> test)
    {
        var options = new DbContextOptionsBuilder<SampleContext>().UseNpgsql(Postgres.ConnectionString).Options;
        await using var context = new SampleContext(options);
        await context.Database.ExecuteSqlRawAsync("DROP SCHEMA IF EXISTS shared_kernel_probe CASCADE", CancellationToken);
        await context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript(), CancellationToken);
        try
        {
            await test(options);
        }
        finally
        {
            await context.Database.ExecuteSqlRawAsync("DROP SCHEMA shared_kernel_probe CASCADE", CancellationToken);
        }
    }

    private sealed class Sample
    {
        public required TransactionId Id { get; init; }

        public ParticipantId Participant { get; init; }

        public DeviceId Device { get; init; }

        public SessionId Session { get; init; }

        public required Money Requested { get; init; }

        public Money? Dispensed { get; init; }
    }

    private sealed class SampleContext(DbContextOptions<SampleContext> options) : DbContext(options)
    {
        public DbSet<Sample> Samples => Set<Sample>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
            configurationBuilder.AddSharedKernelTypes();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.HasDefaultSchema("shared_kernel_probe");
    }
}
