using CashBridge.Providers;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Logging.Abstractions;

namespace CashBridge.UnitTests.Providers;

/// <summary>Rules that apply before any adapter is called. The recovery itself is covered by the contract tests.</summary>
public sealed class RecoveringProviderGatewayTests
{
    private static readonly Money Amount = new(50_000, Currency.PLN);

    private readonly CountingGateway _adapter = new();

    private RecoveringProviderGateway Gateway => new(_adapter, NullLogger<RecoveringProviderGateway>.Instance);

    [Fact]
    public async Task ProviderWithoutCredit_credited_isRejectedWithoutCall()
    {
        var result = await Gateway.CreditAsync(Guid.CreateVersion7(), "account-1", Amount, TestContext.Current.CancellationToken);

        result.ShouldBe(new ProviderOperationResult.Rejected("operation_not_supported"));
        _adapter.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AmountNotPositive_captured_throwsWithoutCall(long minorUnits)
    {
        await Should.ThrowAsync<ArgumentException>(() => Gateway.CaptureAsync(
            Guid.CreateVersion7(), "hold-1", new Money(minorUnits, Currency.PLN), TestContext.Current.CancellationToken));

        _adapter.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task MissingOperationId_used_throwsWithoutCall()
    {
        await Should.ThrowAsync<ArgumentException>(() => Gateway.ReleaseAsync(
            Guid.Empty, "hold-1", TestContext.Current.CancellationToken));

        _adapter.Calls.ShouldBe(0);
    }

    private sealed class CountingGateway : IProviderGateway
    {
        public int Calls { get; private set; }

        public ProviderCapabilities Capabilities { get; } = new(CanCredit: false);

        public Task<ProviderOperationResult> CaptureAsync(Guid operationId, string holdReference, Money amount, CancellationToken cancellationToken) => Count();

        public Task<ProviderOperationResult> ReleaseAsync(Guid operationId, string holdReference, CancellationToken cancellationToken) => Count();

        public Task<ProviderOperationResult> CreditAsync(Guid operationId, string destinationReference, Money amount, CancellationToken cancellationToken) => Count();

        public async Task<ProviderOperationResult?> GetOperationAsync(Guid operationId, CancellationToken cancellationToken) => await Count();

        private Task<ProviderOperationResult> Count()
        {
            Calls++;

            return Task.FromResult<ProviderOperationResult>(ProviderOperationResult.Unknown.Instance);
        }
    }
}
