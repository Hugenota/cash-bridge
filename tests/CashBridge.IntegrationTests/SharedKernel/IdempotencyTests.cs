using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests.SharedKernel;

public sealed class IdempotencyTests(PostgresFixture postgres) : ApiTest(postgres), IAsyncLifetime
{
    private const string Key = "7d1f0a52-0c55-4a53-9d1c-000000000001";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    /// <summary>Runs inside the endpoint, after it has saved its payment and before it answers.</summary>
    private Func<Task> _afterSave = () => Task.CompletedTask;

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await InitializeAsync();
        await ExecuteAsync("DROP SCHEMA IF EXISTS idempotency_probe CASCADE");
        _app = CreateApp();
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<PaymentsContext>();
            await context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript(), CancellationToken);
        }

        await _app.StartAsync(CancellationToken);
        _client = _app.GetTestClient();
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await ExecuteAsync("DROP SCHEMA IF EXISTS idempotency_probe CASCADE");
        await DisposeAsync();
    }

    [Fact]
    public async Task SameRequest_repeated_returnsTheSameAnswerWithOneEffect()
    {
        var first = await PayAsync();
        var second = await PayAsync();

        first.Status.ShouldBe(HttpStatusCode.Created);
        second.ShouldBe(first);
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task SameKey_differentBody_isRefusedWithoutEffect()
    {
        await PayAsync(amount: 100);

        var second = await PayAsync(amount: 200);

        second.Status.ShouldBe(HttpStatusCode.UnprocessableEntity);
        second.Code.ShouldBe("idempotency_key_reused");
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task SameKeyAndBody_onAnotherPath_isRefusedWithoutEffect()
    {
        await PayAsync(path: "/payments/a");

        (await PayAsync(path: "/payments/b")).Code.ShouldBe("idempotency_key_reused");
        (await PayAsync(path: "/payments/a?x=1")).Code.ShouldBe("idempotency_key_reused");
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task SameKey_fromTwoClients_isTwoRequests()
    {
        var first = await PayAsync(client: "bank-a");
        var second = await PayAsync(client: "bank-b");

        second.Status.ShouldBe(HttpStatusCode.Created);
        second.Body.ShouldNotBe(first.Body);
        (await CountPaymentsAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task SecondRequest_whileFirstIsRunning_isRefusedImmediately()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _afterSave = () =>
        {
            started.TrySetResult();

            return release.Task;
        };
        var running = PayAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);

        var secondRequest = PayAsync();
        await Task.WhenAny(secondRequest, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken));
        var answeredWhileRunning = secondRequest.IsCompleted;
        release.SetResult();
        var second = await secondRequest;
        var first = await running;

        answeredWhileRunning.ShouldBeTrue();
        second.Status.ShouldBe(HttpStatusCode.Conflict);
        second.Code.ShouldBe("idempotency_request_in_progress");
        first.Status.ShouldBe(HttpStatusCode.Created);
        (await PayAsync()).ShouldBe(first);
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task FiftyParallelRequests_sameKey_haveOneEffect()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => PayAsync()));

        (await CountPaymentsAsync()).ShouldBe(1);
        answers.Where(a => a.Status == HttpStatusCode.Created).Distinct().ShouldHaveSingleItem();
        answers.Where(a => a.Status != HttpStatusCode.Created).ShouldAllBe(a => a.Code == "idempotency_request_in_progress");
    }

    [Fact]
    public async Task FirstRequest_failsAfterSaving_leavesNothingAndCanBeRepeated()
    {
        _afterSave = () => throw new InvalidOperationException("broken");
        (await PayAsync()).Status.ShouldBe(HttpStatusCode.InternalServerError);
        (await CountPaymentsAsync()).ShouldBe(0);

        _afterSave = () => Task.CompletedTask;

        (await PayAsync()).Status.ShouldBe(HttpStatusCode.Created);
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task FirstRequest_answersThatItMayBeRepeated_isNotStored(HttpStatusCode status)
    {
        (await PayAsync(path: $"/status/{(int)status}")).Status.ShouldBe(status);
        (await CountPaymentsAsync()).ShouldBe(0);
        (await CountKeysAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Key_cannotBeStored_effectDisappearsWithIt()
    {
        await ExecuteAsync("ALTER TABLE idempotency_probe.idempotency_keys ADD CONSTRAINT broken CHECK (false)");

        (await PayAsync()).Status.ShouldBe(HttpStatusCode.InternalServerError);

        (await CountPaymentsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Refusal_withRetryAfter_isNotStored()
    {
        (await PayAsync(path: "/busy")).Status.ShouldBe(HttpStatusCode.Conflict);

        (await CountPaymentsAsync()).ShouldBe(0);
        (await CountKeysAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task ConnectionLost_duringFirstRequest_keyIsUsableAgain()
    {
        // The database sees the same thing when the whole process is killed: the connection disappears.
        _afterSave = () => ExecuteAsync("""
            SELECT pg_terminate_backend(pid) FROM pg_stat_activity
            WHERE state = 'idle in transaction' AND pid <> pg_backend_pid()
            """);
        (await PayAsync()).Status.ShouldBe(HttpStatusCode.InternalServerError);
        (await CountPaymentsAsync()).ShouldBe(0);

        _afterSave = () => Task.CompletedTask;

        (await PayAsync()).Status.ShouldBe(HttpStatusCode.Created);
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Refusal_returned_isRepeatedAndKeepsSavedState()
    {
        var first = await PayAsync(path: "/refusal");
        var second = await PayAsync(path: "/refusal");

        first.Status.ShouldBe(HttpStatusCode.Conflict);
        first.Code.ShouldBe("session_expired");
        second.ShouldBe(first);
        (await CountPaymentsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task EndpointWithUnsavedChanges_answered_doesNotSaveThem()
    {
        (await PayAsync(path: "/unsaved")).Status.ShouldBe(HttpStatusCode.OK);

        (await CountPaymentsAsync()).ShouldBe(0);
        (await CountKeysAsync()).ShouldBe(1);
    }

    [Theory]
    [InlineData(null, "idempotency_key_required")]
    [InlineData("short", "idempotency_key_invalid")]
    [InlineData("fifteen-letters", "idempotency_key_invalid")]
    [InlineData("contains spaces inside", "idempotency_key_invalid")]
    public async Task UnusableKey_sent_isRefusedWithoutEffect(string? key, string code)
    {
        var answer = await PayAsync(key: key);

        answer.Status.ShouldBe(HttpStatusCode.BadRequest);
        answer.Code.ShouldBe(code);
        (await CountPaymentsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task TooLongKey_sent_isRefused() =>
        (await PayAsync(key: new string('a', 201))).Code.ShouldBe("idempotency_key_invalid");

    [Fact]
    public async Task EndpointWithoutAuthenticatedClient_called_failsInsteadOfSharingKeys()
    {
        (await PayAsync(client: null)).Status.ShouldBe(HttpStatusCode.InternalServerError);
        (await CountPaymentsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task EndpointWithoutIdempotency_called_needsNoKey() =>
        (await PayAsync(path: "/plain", key: null)).Status.ShouldBe(HttpStatusCode.OK);

    [Fact]
    public async Task StoredAnswer_readInDatabase_revealsNeitherBodyNorKey()
    {
        var answer = await PayAsync();
        answer.Body.ShouldContain("receipt");

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT response_body, row_to_json(k)::text FROM idempotency_probe.idempotency_keys k";
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).ShouldBeTrue();

        Encoding.UTF8.GetString((byte[])reader[0]).ShouldNotContain("receipt");
        reader.GetString(1).ShouldNotContain(Key);
    }

    [Fact]
    public async Task OldKeys_cleaned_disappearAfterSevenDays()
    {
        await PayAsync();
        var cleaner = _app.Services.GetRequiredService<IdempotencyKeyCleaner<PaymentsContext>>();

        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        await cleaner.DeleteExpiredAsync(CancellationToken);
        (await CountKeysAsync()).ShouldBe(1);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await cleaner.DeleteExpiredAsync(CancellationToken);
        (await CountKeysAsync()).ShouldBe(0);
    }

    private async Task<Answer> PayAsync(
        long amount = 100, string path = "/payments/a", string? key = Key, string? client = "bank-a")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new PaymentRequest(amount)) };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        if (client is not null)
        {
            request.Headers.Add("X-Test-Client", client);
        }

        using var response = await _client.SendAsync(request, CancellationToken);

        return new Answer(
            response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            await response.Content.ReadAsStringAsync(CancellationToken));
    }

    private Task<long> CountPaymentsAsync() => CountAsync("payments");

    private Task<long> CountKeysAsync() => CountAsync("idempotency_keys");

    private async Task<long> CountAsync(string table)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM idempotency_probe.{table}";

        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private WebApplication CreateApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection([new("ConnectionStrings:CashBridge", Postgres.ConnectionString)]);
        builder.Services
            .AddSingleton<TimeProvider>(_clock)
            .AddProblemDetails()
            .AddModuleDatabase<PaymentsContext>(PaymentsContext.Schema)
            .AddIdempotency<PaymentsContext>();
        builder.Services.RemoveHostedServices();

        var app = builder.Build();
        app.UseExceptionHandler();
        app.Use((context, next) =>
        {
            if (context.Request.Headers["X-Test-Client"] is [{ } client])
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", client)], "test"));
            }

            return next(context);
        });
        app.UseIdempotency();

        app.MapPost("/payments/{account}", async (PaymentRequest request, PaymentsContext context) =>
        {
            var payment = await SaveAsync(request, context);

            return TypedResults.Json(new { receipt = payment.Id, payment.Amount }, statusCode: StatusCodes.Status201Created);
        }).RequireIdempotency<PaymentsContext>();
        app.MapPost("/refusal", async (PaymentRequest request, PaymentsContext context) =>
        {
            await SaveAsync(request, context);

            return new Error("session_expired", "The session has expired.").ToProblem(StatusCodes.Status409Conflict);
        }).RequireIdempotency<PaymentsContext>();
        app.MapPost("/status/{status:int}", async (int status, PaymentRequest request, PaymentsContext context) =>
        {
            await SaveAsync(request, context);

            return TypedResults.StatusCode(status);
        }).RequireIdempotency<PaymentsContext>();
        app.MapPost("/busy", async (PaymentRequest request, PaymentsContext context, HttpResponse response) =>
        {
            await SaveAsync(request, context);
            response.Headers.RetryAfter = "1";

            return TypedResults.StatusCode(StatusCodes.Status409Conflict);
        }).RequireIdempotency<PaymentsContext>();
        app.MapPost("/unsaved", (PaymentRequest request, PaymentsContext context) =>
        {
            context.Add(new Payment { Id = Guid.CreateVersion7(), Amount = request.Amount });

            return TypedResults.Ok();
        }).RequireIdempotency<PaymentsContext>();
        app.MapPost("/plain", () => TypedResults.Ok());

        return app;
    }

    private async Task<Payment> SaveAsync(PaymentRequest request, PaymentsContext context)
    {
        var payment = new Payment { Id = Guid.CreateVersion7(), Amount = request.Amount };
        context.Add(payment);
        await context.SaveChangesAsync();
        await _afterSave();

        return payment;
    }

    private sealed record PaymentRequest(long Amount);

    private sealed record Answer(HttpStatusCode Status, string? ContentType, string Body)
    {
        public string? Code => JsonDocument.Parse(Body).RootElement.GetProperty("code").GetString();
    }

    private sealed class Payment
    {
        public required Guid Id { get; init; }

        public required long Amount { get; init; }
    }

    private sealed class PaymentsContext(DbContextOptions<PaymentsContext> options) : ModuleDbContext(options, Schema)
    {
        public const string Schema = "idempotency_probe";

        public DbSet<Payment> Payments => Set<Payment>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.AddIdempotencyKeys();
        }
    }
}

internal static class HostedServiceExtensions
{
    /// <summary>Keeps background work of the module out of a test that calls it directly.</summary>
    public static void RemoveHostedServices(this IServiceCollection services)
    {
        foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType?.Namespace?.StartsWith("CashBridge.", StringComparison.Ordinal) == true).ToList())
        {
            services.Remove(service);
        }
    }
}
