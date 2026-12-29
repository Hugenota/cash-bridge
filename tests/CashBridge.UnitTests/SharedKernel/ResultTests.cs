using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.SharedKernel;

public sealed class ResultTests
{
    private static readonly Error Refusal = new("session_expired", "The session has expired.");

    [Fact]
    public void Success_read_returnsValue()
    {
        Result<int> result = 5;

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(5);
    }

    [Fact]
    public void Failure_read_returnsError()
    {
        Result<int> result = Refusal;

        result.IsSuccess.ShouldBeFalse();
        result.Error.ShouldBe(Refusal);
    }

    [Fact]
    public void Failure_valueRead_throwsWithErrorCode()
    {
        Result<int> result = Refusal;

        Should.Throw<InvalidOperationException>(() => result.Value).Message.ShouldContain("session_expired");
    }

    [Fact]
    public void Success_errorRead_throws()
    {
        Result<int> result = 5;

        Should.Throw<InvalidOperationException>(() => result.Error);
    }

    [Fact]
    public void ResultWithoutValue_created_reportsOutcome()
    {
        Result failure = Refusal;

        Result.Success.IsSuccess.ShouldBeTrue();
        failure.IsSuccess.ShouldBeFalse();
        failure.Error.ShouldBe(Refusal);
    }

    [Fact]
    public void MissingValueOrError_converted_throws()
    {
        Should.Throw<ArgumentNullException>(() => { Result<string> _ = (string)null!; });
        Should.Throw<ArgumentNullException>(() => { Result<string> _ = (Error)null!; });
        Should.Throw<ArgumentNullException>(() => { Result _ = (Error)null!; });
    }
}
