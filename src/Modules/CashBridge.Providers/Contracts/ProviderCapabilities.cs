namespace CashBridge.Providers.Contracts;

/// <param name="CanCredit">The provider accepts funds, so it can take part in deposits.</param>
public sealed record ProviderCapabilities(bool CanCredit);
