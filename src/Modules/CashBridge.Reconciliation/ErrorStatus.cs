using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CashBridge.Reconciliation;

/// <summary>The HTTP status of every refusal in this module, in one place.</summary>
internal static class ErrorStatus
{
    public static ProblemHttpResult ToProblem(this Error error) => error.ToProblem(error.Code switch
    {
        "invalid_request" or "invalid_decision" or "invalid_justification" => StatusCodes.Status400BadRequest,
        "own_proposal" or "foreign_proposal" => StatusCodes.Status403Forbidden,
        "case_not_found" => StatusCodes.Status404NotFound,
        "case_changed" => StatusCodes.Status409Conflict,
        _ => throw new InvalidOperationException($"The refusal {error.Code} has no HTTP status."),
    });
}
