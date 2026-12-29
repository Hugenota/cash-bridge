using CashBridge.SharedKernel;

namespace CashBridge.Providers.Contracts;

public interface IProviderGatewayRegistry
{
    /// <summary>Returns the gateway for one use, or the refusal <c>provider_not_configured</c>.</summary>
    Result<IProviderGateway> Find(ParticipantId provider);
}
