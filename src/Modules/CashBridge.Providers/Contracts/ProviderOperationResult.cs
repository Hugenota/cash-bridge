using CashBridge.SharedKernel;

namespace CashBridge.Providers.Contracts;

/// <summary>The outcome of an operation at a provider. There are exactly three, and a missing answer is not a failure.</summary>
public abstract record ProviderOperationResult
{
    private ProviderOperationResult()
    {
    }

    /// <summary>The provider performed the operation.</summary>
    /// <param name="Amount">The amount moved, or null for a release.</param>
    public sealed record Confirmed(Money? Amount) : ProviderOperationResult;

    /// <summary>The provider refused the operation and did not move any funds.</summary>
    public sealed record Rejected(string Code) : ProviderOperationResult;

    /// <summary>Nobody knows whether the operation was performed. Never treat it as a refusal.</summary>
    public sealed record Unknown : ProviderOperationResult
    {
        private Unknown()
        {
        }

        public static Unknown Instance { get; } = new();
    }
}
