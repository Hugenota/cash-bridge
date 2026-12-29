using System.Net;
using System.Security.Claims;
using System.Text;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel.Events;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.SharedKernel;

/// <summary>Two instances of an application on real sockets, so clients really disconnect and instances really compete.</summary>
public sealed class IdempotencyOverHttpTests(PostgresFixture postgres) : ApiTest(postgres), IAsyncLifetime
{
    private readonly RecordingLoggerProvider _logs = new();
    private readonly string _key = Guid.CreateVersion7().ToString();
    private readonly List<WebApplication> _instances = [];
    private readonly HttpClient _client = new();

    private Func<CancellationToken, Task> _afterSave = _ => Task.CompletedTask;

    async ValueTask IAsyncLifetime.InitializeAsync()
    {
        await InitializeAsync();
        await ExecuteAsync("DROP SCHEMA IF EXISTS transfer_probe CASCADE");
        for (var i = 0; i < 2; i++)
        {
            _instances.Add(CreateApp());
        }

        await using var scope = _instances[0].Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransfersContext>();
        await context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript(), CancellationToken);
        foreach (var instance in _instances)
        {
            await instance.StartAsync(CancellationToken);
        }
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        _client.Dispose();
        foreach (var instance in _instances)
        {
            await instance.DisposeAsync();
        }

        await ExecuteAsync("DROP SCHEMA IF EXISTS transfer_probe CASCADE");
        _logs.Dispose();
        await DisposeAsync();
    }

    [Fact]
    public async Task SameRequest_sentToTwoInstances_hasOneEffectAndOneEvent()
    {
        var answers = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => SendAsync("/transfers", instance: i % 2)));

        answers.Where(answer => answer.Status == HttpStatusCode.OK).Distinct().ShouldHaveSingleItem();
        answers.ShouldAllBe(answer => answer.Status == HttpStatusCode.OK || answer.Status == HttpStatusCode.Conflict);
        await ShouldHaveSavedAsync(1);
    }

    [Fact]
    public async Task Client_disconnectsWhileWorkContinues_getsTheStoredAnswerLater()
    {
        var (started, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var runs = 0;
        _afterSave = async _ =>
        {
            Interlocked.Increment(ref runs);
            started.TrySetResult();
            await release.Task;
        };
        using (var impatient = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken))
        {
            var request = SendAsync("/transfers", cancellationToken: impatient.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
            await impatient.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => request);
        }

        (await SendAsync("/transfers")).Status.ShouldBe(HttpStatusCode.Conflict);
        release.SetResult();

        (await RepeatUntilFinishedAsync("/transfers")).Status.ShouldBe(HttpStatusCode.OK);
        runs.ShouldBe(1);
        await ShouldHaveSavedAsync(1);
    }

    [Fact]
    public async Task Client_disconnectsAndWorkStops_canRepeatFromTheBeginning()
    {
        var started = new TaskCompletionSource();
        _afterSave = async cancellationToken =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        using (var impatient = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken))
        {
            var request = SendAsync("/transfers", cancellationToken: impatient.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
            await impatient.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => request);
        }

        _afterSave = _ => Task.CompletedTask;

        (await RepeatUntilFinishedAsync("/transfers")).Status.ShouldBe(HttpStatusCode.OK);
        await ShouldHaveSavedAsync(1);
    }

    [Fact]
    public async Task Answer_cannotBeStored_isNotSentAsSuccess()
    {
        await ExecuteAsync("ALTER TABLE transfer_probe.idempotency_keys ADD CONSTRAINT broken CHECK (false)");

        (await SendAsync("/transfers")).Status.ShouldBe(HttpStatusCode.InternalServerError);
        await ShouldHaveSavedAsync(0);
    }

    [Fact]
    public async Task Endpoint_hidesDatabaseError_isNotReportedAsSuccess()
    {
        (await SendAsync("/hidden-error")).Status.ShouldBe(HttpStatusCode.InternalServerError);
        await ShouldHaveSavedAsync(0);
    }

    [Theory]
    [InlineData("/empty", HttpStatusCode.NoContent)]
    [InlineData("/text", HttpStatusCode.OK)]
    [InlineData("/large", HttpStatusCode.OK)]
    public async Task AnswerOfAnyShape_repeated_isTheSame(string path, HttpStatusCode expected)
    {
        var first = await SendAsync(path);
        var second = await SendAsync(path, instance: 1);

        first.Status.ShouldBe(expected);
        second.ShouldBe(first);
        await ShouldHaveSavedAsync(1);
    }

    [Fact]
    public async Task MalformedBody_sent_isRefusedAndTheKeyBelongsToIt()
    {
        var first = await SendAsync("/transfers", body: "{");

        first.Status.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync("/transfers", body: "{")).ShouldBe(first);
        await ShouldHaveSavedAsync(0);
    }

    [Fact]
    public async Task Request_loggedAtEveryLevel_revealsNeitherKeyNorAnswer()
    {
        await SendAsync("/text");
        await SendAsync("/text");

        _logs.Entries.ShouldNotBeEmpty();
        _logs.Entries.ShouldAllBe(entry =>
            !entry.Text.Contains(_key, StringComparison.Ordinal) && !entry.Text.Contains("secret-answer", StringComparison.Ordinal));
    }

    private async Task<Answer> RepeatUntilFinishedAsync(string path)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var answer = await SendAsync(path, cancellationToken: limit.Token);
            if (answer.Status != HttpStatusCode.Conflict)
            {
                return answer;
            }

            await Task.Delay(20, limit.Token);
        }
    }

    private async Task<Answer> SendAsync(
        string path, int instance = 0, string body = "{\"amount\":100}", CancellationToken? cancellationToken = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(_instances[instance].Urls.Single()), path));
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        request.Headers.Add("Idempotency-Key", _key);
        using var response = await _client.SendAsync(request, cancellationToken ?? CancellationToken);

        return new Answer(
            response.StatusCode,
            response.Content.Headers.ContentType?.ToString(),
            await response.Content.ReadAsStringAsync(cancellationToken ?? CancellationToken));
    }

    private async Task ShouldHaveSavedAsync(int count)
    {
        await using var scope = _instances[0].Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransfersContext>();
        (await context.Transfers.CountAsync(CancellationToken)).ShouldBe(count);
        (await context.Set<OutboxMessage>().CountAsync(CancellationToken)).ShouldBe(count);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken.None);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private WebApplication CreateApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_logs);
        builder.Configuration.AddInMemoryCollection([new("ConnectionStrings:CashBridge", Postgres.ConnectionString)]);
        builder.Services
            .AddSingleton(TimeProvider.System)
            .AddProblemDetails()
            .AddModuleDatabase<TransfersContext>(TransfersContext.Schema)
            .AddIdempotency<TransfersContext>();
        builder.Services.RemoveHostedServices();

        var app = builder.Build();
        app.UseExceptionHandler();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "bank-a")], "test"));

            return next(context);
        });
        app.UseIdempotency();

        app.MapPost("/transfers", async (TransferRequest request, TransfersContext context, CancellationToken cancellationToken) =>
            TypedResults.Ok(new { id = await SaveAsync(request, context, cancellationToken) })).RequireIdempotency<TransfersContext>();
        app.MapPost("/empty", async (TransferRequest request, TransfersContext context, CancellationToken cancellationToken) =>
        {
            await SaveAsync(request, context, cancellationToken);

            return TypedResults.NoContent();
        }).RequireIdempotency<TransfersContext>();
        app.MapPost("/text", async (TransferRequest request, TransfersContext context, CancellationToken cancellationToken) =>
            TypedResults.Text($"secret-answer {await SaveAsync(request, context, cancellationToken)}")).RequireIdempotency<TransfersContext>();
        app.MapPost("/large", async (TransferRequest request, TransfersContext context, CancellationToken cancellationToken) =>
            TypedResults.Ok(new { id = await SaveAsync(request, context, cancellationToken), text = new string('\u0142', 200_000) }))
            .RequireIdempotency<TransfersContext>();
        app.MapPost("/hidden-error", async (TransferRequest request, TransfersContext context, CancellationToken cancellationToken) =>
        {
            await SaveAsync(request, context, cancellationToken);
            try
            {
                await context.Database.ExecuteSqlRawAsync("SELECT 1 / 0", cancellationToken);
            }
            catch (PostgresException)
            {
            }

            return TypedResults.Ok();
        }).RequireIdempotency<TransfersContext>();

        return app;
    }

    private async Task<Guid> SaveAsync(TransferRequest request, TransfersContext context, CancellationToken cancellationToken)
    {
        var transfer = Transfer.Create(request.Amount);
        context.Add(transfer);
        await context.SaveChangesAsync(cancellationToken);
        await _afterSave(cancellationToken);

        return transfer.Id;
    }

    private sealed record TransferRequest(long Amount);

    private sealed record Answer(HttpStatusCode Status, string? ContentType, string Body);

    [EventName("transfer_probe.created")]
    private sealed record TransferCreated(Guid TransferId) : IIntegrationEvent;

    private sealed class Transfer : AggregateRoot
    {
        public Guid Id { get; private init; }

        public long Amount { get; private init; }

        public static Transfer Create(long amount)
        {
            var transfer = new Transfer { Id = Guid.CreateVersion7(), Amount = amount };
            transfer.Raise(new TransferCreated(transfer.Id));

            return transfer;
        }
    }

    private sealed class TransfersContext(DbContextOptions<TransfersContext> options) : ModuleDbContext(options, Schema)
    {
        public const string Schema = "transfer_probe";

        public DbSet<Transfer> Transfers => Set<Transfer>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.AddIdempotencyKeys();
        }
    }
}
