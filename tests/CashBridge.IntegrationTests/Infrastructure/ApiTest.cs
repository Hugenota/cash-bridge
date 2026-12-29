namespace CashBridge.IntegrationTests.Infrastructure;

/// <summary>
/// Base class for tests that call the API. Every test starts with empty tables, a new host, and a reset clock.
/// All derived classes share one collection, so they never run at the same time on the shared database.
/// </summary>
[Collection<SharedApi>]
[Trait("Category", "Integration")]
public abstract class ApiTest(PostgresFixture postgres) : IAsyncLifetime
{
    protected PostgresFixture Postgres { get; } = postgres;

    protected ApiFactory Api { get; } = new(postgres.ConnectionString);

    protected HttpClient Client => field ??= Api.CreateClient();

    protected static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    // Data is removed before a test, not after it, so the rows of a failed test can still be inspected.
    public async ValueTask InitializeAsync() => await Postgres.ResetAsync(CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Api.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

[CollectionDefinition]
public sealed class SharedApi : ICollectionFixture<PostgresFixture>;
