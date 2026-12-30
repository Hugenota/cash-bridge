using System.Security.Cryptography;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace CashBridge.Participants.Identity;

internal enum StaffRole
{
    Admin,
    Operations,
    Auditor,
}

/// <summary>
/// Everyone who may use the platform, read from <c>Identity</c> and <c>Participants</c>. There are no default secrets,
/// so a missing one stops the start. A value is never part of an error message.
/// </summary>
internal sealed class IdentitySettings
{
    /// <summary>The database keeps at most so many characters.</summary>
    private const int MaxNameLength = 100;
    private const int MinSecretLength = 32;
    private const int MinPasswordLength = 12;
    private const int MinSigningKeyBits = 2048;
    private const int EncryptionKeyBytes = 32;

    private readonly IConfiguration _configuration;
    private readonly bool _development;

    private IdentitySettings(IConfiguration configuration, bool development)
    {
        _configuration = configuration;
        _development = development;

        Issuer = Address("Identity:Issuer");
        SigningKey = ReadSigningKey("Identity:SigningKey");
        EncryptionKey = ReadEncryptionKey("Identity:EncryptionKey");
        BackOffice = new BackOfficeSettings(Address("Identity:BackOffice:Address"), Secret("Identity:BackOffice:ClientSecret", MinSecretLength));
        Users = [.. configuration.GetSection("Identity:Users").GetChildren().Select(ReadUser)];
        Participants = [.. configuration.GetSection("Participants").GetChildren().Select(ReadParticipant)];

        if (!Users.Any(user => user.Role == StaffRole.Admin))
        {
            throw Invalid("Identity:Users", $"must contain a user with the role {nameof(StaffRole.Admin)}");
        }

        // The same identifier can be written in more than one way, so the configuration does not merge it.
        if (Repeated(Participants.Select(participant => participant.Id.Value.ToString())) is { } id)
        {
            throw Invalid("Participants", $"contains the participant {id} more than once");
        }

        if (Repeated(Participants.Select(participant => participant.Client?.Id).OfType<string>().Append(BackOfficeSettings.ClientId)) is { } clientId)
        {
            throw Invalid("Participants", $"uses the ClientId {clientId} more than once");
        }
    }

    public Uri Issuer { get; }

    /// <summary>Null only in Development: the API then creates a key that lives as long as the process.</summary>
    public RsaSecurityKey? SigningKey { get; }

    /// <summary>Null only in Development, like <see cref="SigningKey"/>.</summary>
    public SymmetricSecurityKey? EncryptionKey { get; }

    public BackOfficeSettings BackOffice { get; }

    public IReadOnlyList<UserSettings> Users { get; }

    public IReadOnlyList<ParticipantSettings> Participants { get; }

    public static IdentitySettings Read(IConfiguration configuration, bool development) => new(configuration, development);

    private UserSettings ReadUser(IConfigurationSection section) => new(
        section.Key.Length <= MaxNameLength ? section.Key : throw Invalid(section.Path, $"is longer than {MaxNameLength} characters"),
        Secret($"{section.Path}:Password", MinPasswordLength),
        Choice<StaffRole>($"{section.Path}:Role"));

    private ParticipantSettings ReadParticipant(IConfigurationSection section)
    {
        if (!Guid.TryParse(section.Key, out var id) || id == Guid.Empty)
        {
            throw Invalid(section.Path, "must end with the identifier of the participant");
        }

        return new ParticipantSettings(
            new ParticipantId(id),
            Text($"{section.Path}:Name"),
            Choice<ParticipantType>($"{section.Path}:Type"),
            section["ClientId"] is null
                ? null
                : new ClientSettings(Text($"{section.Path}:ClientId"), Secret($"{section.Path}:ClientSecret", MinSecretLength)));
    }

    private Uri Address(string name) =>
        Uri.TryCreate(_configuration[name], UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps || (_development && address.Scheme == Uri.UriSchemeHttp))
            ? new Uri(address.AbsoluteUri.TrimEnd('/') + "/")
            : throw Invalid(name, "must be an absolute https address (http only in Development)");

    private string Text(string name) =>
        _configuration[name] is { Length: <= MaxNameLength } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw Invalid(name, $"is missing or longer than {MaxNameLength} characters");

    private string Secret(string name, int minLength) =>
        _configuration[name] is { } secret && secret.Trim().Length >= minLength
            ? secret
            : throw Invalid(name, $"is missing or shorter than {minLength} characters");

    private T Choice<T>(string name)
        where T : struct, Enum =>
        Enum.GetNames<T>().Contains(_configuration[name])
            ? Enum.Parse<T>(_configuration[name]!)
            : throw Invalid(name, $"must be one of: {string.Join(", ", Enum.GetNames<T>())}");

    private RsaSecurityKey? ReadSigningKey(string name)
    {
        if (OptionalKey(name) is not { } bytes)
        {
            return null;
        }

        var rsa = RSA.Create();
        try
        {
            rsa.ImportPkcs8PrivateKey(bytes, out _);
        }
        catch (CryptographicException)
        {
            throw Invalid(name, "must be an RSA private key (PKCS#8, base64)");
        }

        return rsa.KeySize >= MinSigningKeyBits
            ? new RsaSecurityKey(rsa)
            : throw Invalid(name, $"must have at least {MinSigningKeyBits} bits");
    }

    private SymmetricSecurityKey? ReadEncryptionKey(string name) => OptionalKey(name) switch
    {
        null => null,
        { Length: EncryptionKeyBytes } bytes => new SymmetricSecurityKey(bytes),
        _ => throw Invalid(name, $"must have {EncryptionKeyBytes} bytes (base64)"),
    };

    private byte[]? OptionalKey(string name)
    {
        var text = _configuration[name];
        if (string.IsNullOrEmpty(text))
        {
            return _development ? null : throw Invalid(name, "is missing. Only Development starts without it");
        }

        var bytes = new byte[text.Length];

        return Convert.TryFromBase64String(text, bytes, out var length) ? bytes[..length] : throw Invalid(name, "must be base64");
    }

    private static string? Repeated(IEnumerable<string> values) =>
        values.GroupBy(value => value, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1)?.Key;

    private static InvalidOperationException Invalid(string name, string problem) => new($"'{name}' {problem}.");
}

internal sealed record BackOfficeSettings(Uri Address, string ClientSecret)
{
    public const string ClientId = "backoffice";
}

internal sealed record UserSettings(string Name, string Password, StaffRole Role);

internal sealed record ClientSettings(string Id, string Secret);

internal sealed record ParticipantSettings(ParticipantId Id, string Name, ParticipantType Type, ClientSettings? Client);
