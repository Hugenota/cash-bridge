using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using CashBridge.SharedKernel.Http;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.SharedKernel.Idempotency;

/// <summary>Marks an endpoint that needs an idempotency key and names the module context that it writes to.</summary>
internal sealed record IdempotencyMetadata(Type ContextType, bool CallsOtherModules);

/// <summary>
/// Runs an endpoint and stores its answer in one database transaction. It is a middleware and not an endpoint filter,
/// because a filter runs after the request body has been read and before the response is written.
/// </summary>
internal sealed class IdempotencyMiddleware(RequestDelegate next, TimeProvider clock) : IDisposable
{
    /// <summary>
    /// The connection pool has 100 connections by default. If all of them belonged to requests that wait for a second
    /// one, the whole API would stop.
    /// </summary>
    private const int MaxRequestsWithTwoConnections = 40;

    private const string HeaderName = "Idempotency-Key";
    private const int MinKeyLength = 16;
    private const int MaxKeyLength = 200;

    private static readonly Error KeyRequired =
        new("idempotency_key_required", $"The {HeaderName} header is required.");

    private static readonly Error KeyInvalid = new(
        "idempotency_key_invalid",
        $"The {HeaderName} header must have {MinKeyLength} to {MaxKeyLength} printable ASCII characters without spaces. Use a random UUID.");

    private static readonly Error KeyReused =
        new("idempotency_key_reused", "This idempotency key was already used for a different request.");

    private static readonly Error InProgress =
        new("idempotency_request_in_progress", "The first request with this idempotency key is still running. Try again.");

    private static readonly Error TooManyRequests =
        new("too_many_requests", "Too many operations are running. Try again.");

    private readonly ConcurrencyLimiter _twoConnections = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = MaxRequestsWithTwoConnections,
        QueueLimit = 100,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    });

    public void Dispose() => _twoConnections.Dispose();

    public async Task InvokeAsync(HttpContext http)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<IdempotencyMetadata>() is not { } metadata)
        {
            await next(http);

            return;
        }

        var clientId = http.User.FindFirst("sub")?.Value
            ?? throw new InvalidOperationException("An idempotent endpoint requires an authenticated client.");
        var key = http.Request.Headers[HeaderName].ToString();
        if (key.Length == 0)
        {
            await KeyRequired.ToProblem(StatusCodes.Status400BadRequest).ExecuteAsync(http);

            return;
        }

        if (key.Length is < MinKeyLength or > MaxKeyLength || key.Any(c => c is <= ' ' or > '~'))
        {
            await KeyInvalid.ToProblem(StatusCodes.Status400BadRequest).ExecuteAsync(http);

            return;
        }

        var context = (ModuleDbContext)http.RequestServices.GetRequiredService(metadata.ContextType);
        if (!metadata.CallsOtherModules)
        {
            await ExecuteOnceAsync(http, context, clientId, key);

            return;
        }

        // Waiting here is harmless, because the request holds no connection yet.
        using var permit = await _twoConnections.AcquireAsync(1, http.RequestAborted);
        if (!permit.IsAcquired)
        {
            http.Response.Headers.RetryAfter = "1";
            await TooManyRequests.ToProblem(StatusCodes.Status429TooManyRequests).ExecuteAsync(http);

            return;
        }

        await ExecuteOnceAsync(http, context, clientId, key);
    }

    private async Task ExecuteOnceAsync(HttpContext http, ModuleDbContext context, string clientId, string key)
    {
        var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId}\n{key}"));
        var requestHash = await HashRequestAsync(http.Request, http.RequestAborted);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, http.RequestAborted);

        // The lock belongs to the transaction. It disappears with a lost connection, so a key can never get stuck.
        var lockId = BitConverter.ToInt64(keyHash);
        var locked = await context.Database
            .SqlQuery<bool>($"""SELECT pg_try_advisory_xact_lock({lockId}) AS "Value" """)
            .ToListAsync(http.RequestAborted);
        if (!locked[0])
        {
            http.Response.Headers.RetryAfter = "1";
            await InProgress.ToProblem(StatusCodes.Status409Conflict).ExecuteAsync(http);

            return;
        }

        var stored = await context.Set<IdempotencyKey>().AsNoTracking()
            .SingleOrDefaultAsync(k => k.ClientId == clientId && k.KeyHash == keyHash, http.RequestAborted);
        if (stored is not null)
        {
            await transaction.DisposeAsync();
            await ReplayAsync(http, stored, requestHash, key);

            return;
        }

        var body = await RunEndpointAsync(http);

        // Without a commit, the client can repeat the request with the same key.
        if (IsFinal(http.Response))
        {
            // The endpoint has already saved what it wanted to keep.
            context.ChangeTracker.Clear();
            context.Add(new IdempotencyKey
            {
                ClientId = clientId,
                KeyHash = keyHash,
                RequestHash = requestHash,
                StatusCode = http.Response.StatusCode,
                ContentType = http.Response.ContentType,
                ResponseBody = ResponseCipher.Encrypt(body, clientId, key),
                CreatedAt = clock.GetUtcNow(),
            });

            // The work is done, so a client that has just disconnected must not undo it.
            await context.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }

        await http.Response.Body.WriteAsync(body, http.RequestAborted);
    }

    /// <summary>
    /// A server error, a limit, and every refusal with a <c>Retry-After</c> header are temporary. Storing them would
    /// repeat an outdated refusal for seven days.
    /// </summary>
    private static bool IsFinal(HttpResponse response) =>
        response.StatusCode is < StatusCodes.Status500InternalServerError and not StatusCodes.Status429TooManyRequests
        && response.Headers.RetryAfter.Count == 0;

    /// <summary>Runs the endpoint and keeps its answer back until the transaction is committed.</summary>
    private async Task<byte[]> RunEndpointAsync(HttpContext http)
    {
        var original = http.Response.Body;
        using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try
        {
            await next(http);
        }
        finally
        {
            http.Response.Body = original;
        }

        return buffer.ToArray();
    }

    private static async Task ReplayAsync(HttpContext http, IdempotencyKey stored, byte[] requestHash, string key)
    {
        if (!stored.RequestHash.AsSpan().SequenceEqual(requestHash))
        {
            await KeyReused.ToProblem(StatusCodes.Status422UnprocessableEntity).ExecuteAsync(http);

            return;
        }

        http.Response.StatusCode = stored.StatusCode;
        http.Response.ContentType = stored.ContentType;
        await http.Response.Body.WriteAsync(ResponseCipher.Decrypt(stored.ResponseBody, stored.ClientId, key), http.RequestAborted);
    }

    /// <summary>Covers the method and the full path, so the answer of one operation is never returned for another one.</summary>
    private static async Task<byte[]> HashRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.PathBase}{request.Path}{request.QueryString}\n"));
        hash.AppendData(await SHA256.HashDataAsync(request.Body, cancellationToken));
        request.Body.Position = 0;

        return hash.GetHashAndReset();
    }
}
