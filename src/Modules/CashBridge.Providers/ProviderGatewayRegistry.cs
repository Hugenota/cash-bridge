using CashBridge.Providers.Contracts;
using CashBridge.Providers.DemoBank;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Logging;

namespace CashBridge.Providers;

internal sealed class ProviderGatewayRegistry(
    IEnumerable<ProviderConnection> connections, IHttpClientFactory httpClients, ILoggerFactory loggers) : IProviderGatewayRegistry
{
    private readonly Dictionary<ParticipantId, ProviderConnection> _connections =
        connections.ToDictionary(connection => connection.Provider);

    public Result<IProviderGateway> Find(ParticipantId provider)
    {
        if (!_connections.TryGetValue(provider, out var connection))
        {
            return new Error("provider_not_configured", "The provider has no connection configured.");
        }

        // A new kind of provider is one more line here and its adapter.
        var http = httpClients.CreateClient(connection.HttpClientName);
        IProviderGateway adapter = connection.Adapter switch
        {
            ProviderAdapter.DemoBank => new DemoBankAdapter(http, loggers.CreateLogger<DemoBankAdapter>()),
            _ => throw new InvalidOperationException($"There is no adapter {connection.Adapter}."),
        };

        return new RecoveringProviderGateway(adapter, loggers.CreateLogger<RecoveringProviderGateway>());
    }
}
