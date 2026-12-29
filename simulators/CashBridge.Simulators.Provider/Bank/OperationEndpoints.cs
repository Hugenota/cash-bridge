using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace CashBridge.Simulators.Provider.Bank;

/// <summary>The API for CashBridge. Refusals are results of an operation, so they come with status 200.</summary>
internal static class OperationEndpoints
{
    public static void MapOperations(this IEndpointRouteBuilder endpoints, string apiKey)
    {
        var expectedKey = Hash(apiKey);
        var operations = endpoints.MapGroup("/v1/operations/{id:guid}");
        operations.AddEndpointFilter(async (context, next) =>
            HasKey(context.HttpContext.Request, expectedKey) ? await next(context) : Results.Unauthorized());

        operations.MapPut("", async (Guid id, OperationRequest? request, OperationProcessor processor, CancellationToken cancellationToken) =>
            request?.ToOrder() is not { } order
                ? Results.BadRequest()
                : await processor.ProcessAsync(id, order, cancellationToken) is { } operation
                    ? Results.Ok(OperationResponse.From(operation))
                    : Results.Conflict());

        operations.MapGet("", async (Guid id, OperationProcessor processor, CancellationToken cancellationToken) =>
            await processor.FindAsync(id, cancellationToken) is { } operation
                ? Results.Ok(OperationResponse.From(operation))
                : Results.NotFound());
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
            if (string.IsNullOrWhiteSpace(target) || target.Length > 100)
            {
                return null;
            }

            return Type switch
            {
                "release" => new OperationOrder(Type, target, null, null),
                "capture" or "credit" when Amount is { MinorUnits: > 0, Currency.Length: 3 } =>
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
