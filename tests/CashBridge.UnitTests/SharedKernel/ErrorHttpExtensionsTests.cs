using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Http;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class ErrorHttpExtensionsTests
{
    [Fact]
    public void Error_mappedToProblem_carriesStatusCodeAndMessage()
    {
        var problem = new Error("session_expired", "The session has expired.").ToProblem(409);

        problem.StatusCode.ShouldBe(409);
        problem.ProblemDetails.Status.ShouldBe(409);
        problem.ProblemDetails.Detail.ShouldBe("The session has expired.");
        problem.ProblemDetails.Extensions["code"].ShouldBe("session_expired");
    }
}
