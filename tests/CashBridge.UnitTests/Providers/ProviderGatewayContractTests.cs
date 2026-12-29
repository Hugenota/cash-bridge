using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;

namespace CashBridge.UnitTests.Providers;

/// <summary>
/// Behavior required from every provider, whatever its protocol. A new adapter derives from this class
/// and supplies a stub that speaks the protocol of that provider.
/// </summary>
public abstract class ProviderGatewayContractTests
{
    private static readonly Money Amount = new(50_000, Currency.PLN);

    public static TheoryData<OperationType> OperationTypes => [.. Enum.GetValues<OperationType>()];

    /// <summary>Failures after which nobody can tell whether the provider performed the operation.</summary>
    public static TheoryData<StubReply> UnclearReplies =>
        [StubReply.ServerError, StubReply.ConnectionLost, StubReply.Unreadable, StubReply.NoReply];

    protected abstract ProviderStub Stub { get; }

    protected abstract IProviderGateway Gateway { get; }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(OperationTypes))]
    public async Task Operation_performedByProvider_isConfirmed(OperationType type)
    {
        var result = await SendAsync(type, Guid.CreateVersion7());

        result.ShouldBe(new ProviderOperationResult.Confirmed(type == OperationType.Release ? null : Amount));
        Stub.Performed.ShouldHaveSingleItem().Type.ShouldBe(type);
    }

    [Fact]
    public async Task Capture_sent_carriesHoldAndAmount()
    {
        var operationId = Guid.CreateVersion7();

        await Gateway.CaptureAsync(operationId, "hold-1", new Money(30_050, Currency.EUR), CancellationToken);

        Stub.Performed.ShouldBe([new StubOperation(operationId, OperationType.Capture, "hold-1", new Money(30_050, Currency.EUR))]);
    }

    [Fact]
    public async Task Credit_sent_carriesDestinationAndAmount()
    {
        var operationId = Guid.CreateVersion7();

        await Gateway.CreditAsync(operationId, "account-1", Amount, CancellationToken);

        Stub.Performed.ShouldBe([new StubOperation(operationId, OperationType.Credit, "account-1", Amount)]);
    }

    [Theory]
    [MemberData(nameof(OperationTypes))]
    public async Task Operation_refusedByProvider_isRejectedWithCodeAndNotRepeated(OperationType type)
    {
        Stub.RefuseWith("account_blocked");

        var result = await SendAsync(type, Guid.CreateVersion7());

        result.ShouldBe(new ProviderOperationResult.Rejected("account_blocked"));
        Stub.Calls.ShouldBe([StubCall.Send]);
    }

    [Theory]
    [MemberData(nameof(UnclearReplies))]
    public async Task UnclearReply_operationWasPerformed_isConfirmedAfterQueryWithoutSendingAgain(StubReply reply)
    {
        Stub.PerformButReply(reply);

        var result = await SendAsync(OperationType.Capture, Guid.CreateVersion7());

        result.ShouldBeOfType<ProviderOperationResult.Confirmed>();
        Stub.Calls.ShouldBe([StubCall.Send, StubCall.Query]);
        Stub.Performed.Count.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(UnclearReplies))]
    public async Task UnclearReply_operationWasNotPerformed_isSentAgainWithTheSameIdAfterQuery(StubReply reply)
    {
        var operationId = Guid.CreateVersion7();
        Stub.IgnoreAndReply(reply);

        var result = await SendAsync(OperationType.Capture, operationId);

        result.ShouldBeOfType<ProviderOperationResult.Confirmed>();
        Stub.Calls.ShouldBe([StubCall.Send, StubCall.Query, StubCall.Send]);
        Stub.Performed.ShouldHaveSingleItem().Id.ShouldBe(operationId);
    }

    [Theory]
    [MemberData(nameof(UnclearReplies))]
    public async Task UnclearReply_everyTime_isUnknownAndNotSentAgain(StubReply reply)
    {
        Stub.AlwaysReply(reply);

        var result = await SendAsync(OperationType.Capture, Guid.CreateVersion7());

        result.ShouldBe(ProviderOperationResult.Unknown.Instance);
        Stub.Calls.ShouldBe([StubCall.Send, StubCall.Query], "without an answer about the state nothing may be sent again");
    }

    [Theory]
    [MemberData(nameof(UnclearReplies))]
    public async Task UnclearReply_toQuery_isUnknownAndNotMissing(StubReply reply)
    {
        Stub.AlwaysReply(reply);

        var result = await Stub.RunAsync(Gateway.GetOperationAsync(Guid.CreateVersion7(), CancellationToken));

        result.ShouldBe(ProviderOperationResult.Unknown.Instance);
    }

    [Fact]
    public async Task Operation_repeatedWithTheSameId_isPerformedOnce()
    {
        var operationId = Guid.CreateVersion7();

        var first = await SendAsync(OperationType.Capture, operationId);
        var second = await SendAsync(OperationType.Capture, operationId);

        second.ShouldBe(first);
        Stub.Performed.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(OperationType.Capture, "hold-1", 1)]
    [InlineData(OperationType.Capture, "hold-2", 50_000)]
    [InlineData(OperationType.Release, "hold-1", 0)]
    [InlineData(OperationType.Credit, "hold-1", 50_000)]
    public async Task OperationId_reusedForAnotherOrder_isUnknownWhetherTheFirstWasPerformedOrRefused(
        OperationType type, string reference, long minorUnits)
    {
        foreach (var refusal in new[] { null, "account_blocked" })
        {
            var operationId = Guid.CreateVersion7();
            Stub.RefuseWith(refusal);
            await Gateway.CaptureAsync(operationId, "hold-1", Amount, CancellationToken);
            Stub.Calls.Clear();

            var result = type switch
            {
                OperationType.Capture => await Gateway.CaptureAsync(operationId, reference, new Money(minorUnits, Currency.PLN), CancellationToken),
                OperationType.Release => await Gateway.ReleaseAsync(operationId, reference, CancellationToken),
                _ => await Gateway.CreditAsync(operationId, reference, new Money(minorUnits, Currency.PLN), CancellationToken),
            };

            result.ShouldBe(ProviderOperationResult.Unknown.Instance);
            Stub.Calls.Count(call => call == StubCall.Send).ShouldBe(1);
        }
    }

    [Fact]
    public async Task Release_holdNoLongerExists_isConfirmed()
    {
        Stub.LoseHolds();

        var result = await SendAsync(OperationType.Release, Guid.CreateVersion7());

        result.ShouldBe(new ProviderOperationResult.Confirmed(null));
    }

    [Fact]
    public async Task Capture_holdNoLongerExists_isRejected()
    {
        Stub.LoseHolds();

        var result = await SendAsync(OperationType.Capture, Guid.CreateVersion7());

        result.ShouldBeOfType<ProviderOperationResult.Rejected>();
    }

    [Fact]
    public async Task Query_operationKnownToProvider_returnsItsResult()
    {
        var operationId = Guid.CreateVersion7();
        await SendAsync(OperationType.Capture, operationId);

        var result = await Gateway.GetOperationAsync(operationId, CancellationToken);

        result.ShouldBe(new ProviderOperationResult.Confirmed(Amount));
    }

    [Fact]
    public async Task Query_operationNotKnownToProvider_returnsNull() =>
        (await Gateway.GetOperationAsync(Guid.CreateVersion7(), CancellationToken)).ShouldBeNull();

    [Fact]
    public async Task Caller_cancels_throwsInsteadOfReportingAResult()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
        Stub.AlwaysReply(StubReply.NoReply);

        var capture = Gateway.CaptureAsync(Guid.CreateVersion7(), "hold-1", Amount, cancellation.Token);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => capture);
    }

    [Fact]
    public async Task Provider_keepsFailing_isNotCalledUntilTheBreakEnds()
    {
        Stub.AlwaysReply(StubReply.ServerError);
        for (var i = 0; i < 10; i++)
        {
            await SendAsync(OperationType.Capture, Guid.CreateVersion7());
        }

        Stub.Recover();
        Stub.Calls.Clear();
        var duringBreak = await SendAsync(OperationType.Capture, Guid.CreateVersion7());
        var callsDuringBreak = Stub.Calls.Count;
        Stub.Clock.Advance(TimeSpan.FromMinutes(1));
        var afterBreak = await SendAsync(OperationType.Capture, Guid.CreateVersion7());

        duringBreak.ShouldBe(ProviderOperationResult.Unknown.Instance);
        callsDuringBreak.ShouldBe(0);
        afterBreak.ShouldBeOfType<ProviderOperationResult.Confirmed>();
    }

    private Task<ProviderOperationResult> SendAsync(OperationType type, Guid operationId) => Stub.RunAsync(type switch
    {
        OperationType.Capture => Gateway.CaptureAsync(operationId, "hold-1", Amount, CancellationToken),
        OperationType.Release => Gateway.ReleaseAsync(operationId, "hold-1", CancellationToken),
        OperationType.Credit => Gateway.CreditAsync(operationId, "account-1", Amount, CancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    });
}
