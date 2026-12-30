using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CashBridge.Simulators.Provider.Failures;

namespace CashBridge.Simulators.Provider.Bank;

/// <summary>The API for CashBridge. Refusals are results of an operation, so they come with status 200.</summary>
internal static class OperationEndpoints
{
    private const string Path = "/v1/operations";

    public static void MapOperations(this WebApplication app, string apiKey)
    {
        // Not an endpoint filter, because filters run after the body has been read.
        var expectedKey = Hash(apiKey);
        app.Use((context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments(Path) || HasKey(context.Request, expectedKey))
            {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;

            return Task.CompletedTask;
        });

        var operations = app.MapGroup(Path + "/{id:guid}");

        operations.MapPut("", PerformAsync);

        operations.MapGet("", async (
            Guid id, OperationProcessor processor, BankFailures failures, TimeProvider clock, HttpContext http, CancellationToken cancellationToken) =>
        {
            if (failures.IsSilent)
            {
                return await SayNothingAsync(http, clock, cancellationToken);
            }

            return await processor.FindAsync(id, cancellationToken) is { } operation
                ? Results.Ok(OperationResponse.From(operation))
                : Results.NotFound();
        });
    }

    private static async Task<IResult> PerformAsync(
        Guid id,
        OperationRequest? request,
        OperationProcessor processor,
        BankFailures failures,
        TimeProvider clock,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        if (request?.ToOrder() is not { } order)
        {
            return Results.BadRequest();
        }

        var timeout = failures.TakeTimeout();
        if (timeout is { IsPerformed: false })
        {
            return await SayNothingAsync(http, clock, cancellationToken);
        }

        var operation = await processor.ProcessAsync(id, order, cancellationToken);
        if (timeout is not null)
        {
            return await SayNothingAsync(http, clock, cancellationToken);
        }

        if (failures.Take(BankFailure.Slow) is { } slow)
        {
            await Task.Delay(TimeSpan.FromSeconds(slow.Seconds ?? 3), clock, cancellationToken);
        }

        return operation is null ? Results.Conflict() : Results.Ok(OperationResponse.From(operation));
    }

    /// <summary>Keeps the connection open until the client gives up, as a server does that is stuck.</summary>
    private static async Task<IResult> SayNothingAsync(HttpContext http, TimeProvider clock, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), clock, cancellationToken).ContinueWith(
            _ => http.Abort(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        return Results.Empty;
    }

    private static bool HasKey(HttpRequest request, byte[] expected) =>
        AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header)
        && header is { Scheme: "Bearer", Parameter: { } key }
        && CryptographicOperations.FixedTimeEquals(Hash(key), expected);

    // Equal lengths, so the comparison does not reveal the length of the key.
    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private sealed record AmountDto(long MinorUnits, string? Currency);

    private sealed record OperationRequest(string? Type, string? HoldId, string? AccountId, AmountDto? Amount)
    {
        /// <summary>Returns null when a required field is missing or wrong.</summary>
        public OperationOrder? ToOrder()
        {
            var target = Type == "credit" ? AccountId : HoldId;
            if (string.IsNullOrWhiteSpace(target) || target.Length > 100 || target.Any(char.IsControl))
            {
                return null;
            }

            return Type switch
            {
                "release" => new OperationOrder(Type, target, null, null),
                "capture" or "credit" when Amount is { MinorUnits: > 0, Currency.Length: 3 } && Amount.Currency.All(char.IsAsciiLetter) =>
                    new OperationOrder(Type, target, Amount.MinorUnits, Amount.Currency),
                _ => null,
            };
        }
    }

    /// <summary>Repeats the whole order, so CashBridge can check that the result belongs to it.</summary>
    private sealed record OperationResponse(
        Guid OperationId, string Type, string? HoldId, string? AccountId, AmountDto? Amount, string Status, string? Code)
    {
        public static OperationResponse From(Operation operation) => new(
            operation.Id,
            operation.Order.Type,
            operation.Order.Type == "credit" ? null : operation.Order.Target,
            operation.Order.Type == "credit" ? operation.Order.Target : null,
            operation.Order.Amount is { } amount ? new AmountDto(amount, operation.Order.Currency) : null,
            operation.RejectionCode is null ? "completed" : "rejected",
            operation.RejectionCode);
    }
}
