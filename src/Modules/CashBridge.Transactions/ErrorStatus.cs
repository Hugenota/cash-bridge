using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CashBridge.Transactions;

/// <summary>The HTTP status of every refusal in this module, in one place.</summary>
internal static class ErrorStatus
{
    public static ProblemHttpResult ToProblem(this Error error) => error.ToProblem(error.Code switch
    {
        "invalid_amount" or "invalid_customer_ref" or "invalid_hold_reference" or "amount_mismatch"
            or "operation_not_supported" or "currency_not_supported" or "invalid_request" =>
            StatusCodes.Status400BadRequest,
        "participant_suspended" => StatusCodes.Status403Forbidden,
        "session_not_found" or "transaction_not_found" => StatusCodes.Status404NotFound,
        "session_expired" or "session_already_claimed" or "invalid_transition" or "device_busy" or "hold_already_used" =>
            StatusCodes.Status409Conflict,
        "too_many_failed_claims" => StatusCodes.Status429TooManyRequests,
        _ => throw new InvalidOperationException($"The refusal {error.Code} has no HTTP status."),
    });
}
