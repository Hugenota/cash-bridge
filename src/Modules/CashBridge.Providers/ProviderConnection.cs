using CashBridge.SharedKernel;
using Microsoft.Extensions.Configuration;

namespace CashBridge.Providers;

internal enum ProviderAdapter
{
    DemoBank,
}

/// <summary>How to reach one provider, read from <c>Providers:{participantId}</c>. The key is a secret, so it is never printed.</summary>
internal sealed class ProviderConnection
{
    private const string Section = "Providers";

    private ProviderConnection(IConfigurationSection section, bool allowHttp)
    {
        if (!Guid.TryParse(section.Key, out var id))
        {
            throw new InvalidOperationException($"'{section.Path}' must end with the identifier of a participant.");
        }

        Provider = new ParticipantId(id);
        Adapter = Enum.GetNames<ProviderAdapter>().Contains(section[nameof(Adapter)])
            ? Enum.Parse<ProviderAdapter>(section[nameof(Adapter)]!)
            : throw Invalid(section, nameof(Adapter), $"must be one of: {string.Join(", ", Enum.GetNames<ProviderAdapter>())}");
        BaseAddress = Uri.TryCreate(section[nameof(BaseAddress)], UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || (allowHttp && address.Scheme == Uri.UriSchemeHttp))
            // Without the final slash the last part of the path would be replaced by the path of a request.
            ? new Uri(address.AbsoluteUri.TrimEnd('/') + "/")
            : throw Invalid(section, nameof(BaseAddress), "must be an absolute https address (http only in Development)");
        // The key travels in a header, which cannot carry any other character.
        ApiKey = section[nameof(ApiKey)] is { Length: > 0 } key && key.All(character => character is > ' ' and <= '~')
            ? key
            : throw Invalid(section, nameof(ApiKey), "is missing or has a character other than visible ASCII");
    }

    public ParticipantId Provider { get; }

    public ProviderAdapter Adapter { get; }

    public Uri BaseAddress { get; }

    public string ApiKey { get; }

    /// <summary>Every provider has its own client, so an outage of one never opens the circuit of another.</summary>
    public string HttpClientName => $"provider-{Provider.Value}";

    /// <summary>Throws on an invalid setting, so a mistake stops the start instead of the first withdrawal.</summary>
    public static IReadOnlyList<ProviderConnection> ReadAll(IConfiguration configuration, bool allowHttp)
    {
        List<ProviderConnection> connections =
            [.. configuration.GetSection(Section).GetChildren().Select(section => new ProviderConnection(section, allowHttp))];

        // The same identifier can be written with and without hyphens, so the configuration does not merge it.
        var repeated = connections.GroupBy(connection => connection.Provider).FirstOrDefault(group => group.Count() > 1);

        return repeated is null
            ? connections
            : throw new InvalidOperationException($"'{Section}' configures the participant {repeated.Key.Value} more than once.");
    }

    private static InvalidOperationException Invalid(IConfigurationSection section, string setting, string problem) =>
        new($"'{section.Path}:{setting}' {problem}.");
}
