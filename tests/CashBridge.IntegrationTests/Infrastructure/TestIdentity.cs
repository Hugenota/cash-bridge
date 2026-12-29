using System.Security.Cryptography;
using CashBridge.SharedKernel;

namespace CashBridge.IntegrationTests.Infrastructure;

/// <summary>The participants and the user of every test host. Secrets are random, so none is kept in the repository.</summary>
public static class TestIdentity
{
    public const string BankClientId = "demo-bank";
    public const string BackOfficeClientId = "backoffice";
    public const string BackOfficeAddress = "https://backoffice.test/";
    public const string AdminName = "admin";

    public static ParticipantId Bank { get; } = new(Guid.Parse("019b6a00-0000-7000-8000-00000000000a"));

    public static string BankSecret { get; } = NewSecret();

    public static string BackOfficeSecret { get; } = NewSecret();

    public static string AdminPassword { get; } = NewSecret();

    public static IReadOnlyDictionary<string, string> Settings { get; } = new Dictionary<string, string>
    {
        ["Identity:Issuer"] = "https://cashbridge.test/",
        ["Identity:SigningKey"] = NewSigningKey(),
        ["Identity:EncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        ["Identity:BackOffice:Address"] = BackOfficeAddress,
        ["Identity:BackOffice:ClientSecret"] = BackOfficeSecret,
        [$"Identity:Users:{AdminName}:Role"] = "Admin",
        [$"Identity:Users:{AdminName}:Password"] = AdminPassword,
        [$"Participants:{Bank.Value}:Name"] = "Demo Bank",
        [$"Participants:{Bank.Value}:Type"] = "Provider",
        [$"Participants:{Bank.Value}:ClientId"] = BankClientId,
        [$"Participants:{Bank.Value}:ClientSecret"] = BankSecret,
    };

    public static string NewSecret() => RandomNumberGenerator.GetHexString(40);

    public static string NewSigningKey()
    {
        using var rsa = RSA.Create(2048);

        return Convert.ToBase64String(rsa.ExportPkcs8PrivateKey());
    }
}
