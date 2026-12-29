using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CashBridge.SharedKernel.Http;

public static class ErrorHttpExtensions
{
    /// <summary>The name of the ProblemDetails field that holds the stable error code.</summary>
    public const string CodeKey = "code";

    /// <summary>Maps an expected refusal to ProblemDetails. The endpoint picks the status, because the domain does not know HTTP.</summary>
    public static ProblemHttpResult ToProblem(this Error error, int statusCode) =>
        TypedResults.Problem(
            detail: error.Message,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?> { [CodeKey] = error.Code });
}
