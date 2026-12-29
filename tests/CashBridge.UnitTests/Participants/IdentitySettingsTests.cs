using System.Security.Cryptography;
using CashBridge.Participants.Identity;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Configuration;

namespace CashBridge.UnitTests.Participants;

public sealed class IdentitySettingsTests
{
    private const string Bank = "019b6a00-0000-7000-8000-00000000000a";
    private static readonly string Secret = new('s', 32);
    private static readonly string SigningKey = NewSigningKey(2048);

    [Fact]
    public void CompleteSettings_read_describeEveryone()
    {
        var settings = Read(Valid(), development: false);

        settings.Issuer.ShouldBe(new Uri("https://cashbridge.test/"));
        settings.BackOffice.Address.ShouldBe(new Uri("https://backoffice.test/"));
        settings.Users.ShouldHaveSingleItem().Name.ShouldBe("admin");
        var bank = settings.Participants.Single(participant => participant.Client is not null);
        bank.Id.ShouldBe(new ParticipantId(Guid.Parse(Bank)));
        bank.Client!.Id.ShouldBe("demo-bank");
    }

    [Theory]
    [InlineData("Identity:Issuer", null)]
    [InlineData("Identity:Issuer", "http://cashbridge.test")]
    [InlineData("Identity:SigningKey", null)]
    [InlineData("Identity:SigningKey", "not-a-key")]
    [InlineData("Identity:EncryptionKey", null)]
    [InlineData("Identity:EncryptionKey", "c2hvcnQ=")]
    [InlineData("Identity:BackOffice:Address", null)]
    [InlineData("Identity:BackOffice:Address", "http://backoffice.test")]
    [InlineData("Identity:BackOffice:ClientSecret", null)]
    [InlineData("Identity:BackOffice:ClientSecret", "change-me")]
    [InlineData("Identity:Users:admin:Password", null)]
    [InlineData("Identity:Users:admin:Password", "short")]
    [InlineData("Identity:Users:admin:Role", null)]
    [InlineData("Identity:Users:admin:Role", "7")]
    [InlineData("Identity:Users:admin:Role", "Boss")]
    [InlineData("Participants:" + Bank + ":Name", " ")]
    // The database keeps at most 100 characters.
    [InlineData("Participants:" + Bank + ":Name", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("Participants:" + Bank + ":ClientId", "")]
    [InlineData("Participants:" + Bank + ":ClientId", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("Participants:" + Bank + ":Type", "Bank")]
    [InlineData("Participants:" + Bank + ":ClientSecret", null)]
    [InlineData("Participants:" + Bank + ":ClientSecret", "change-me-bank-secret")]
    public void MissingOrWeakSetting_read_stopsTheStartAndNamesTheSetting(string name, string? value)
    {
        var settings = Valid();
        settings[name] = value;

        var error = Should.Throw<InvalidOperationException>(() => Read(settings, development: false));

        error.Message.ShouldContain(name);
        error.ToString().ShouldNotContain(Secret);
        if (value is { Length: > 1 })
        {
            error.ToString().ShouldNotContain($"'{value}'");
        }
    }

    [Fact]
    public void SigningKeyTooShort_read_stopsTheStart()
    {
        var settings = Valid();
        settings["Identity:SigningKey"] = NewSigningKey(1024);

        Should.Throw<InvalidOperationException>(() => Read(settings, development: false)).Message.ShouldContain("SigningKey");
    }

    [Fact]
    public void ConfigurationWithoutAdmin_read_stopsTheStart()
    {
        var settings = Valid();
        settings["Identity:Users:admin:Role"] = "Auditor";

        Should.Throw<InvalidOperationException>(() => Read(settings, development: false)).Message.ShouldContain("Identity:Users");
    }

    [Theory]
    [InlineData("demo-bank")]
    [InlineData("backoffice")]
    public void ClientIdentifierUsedTwice_read_stopsTheStart(string clientId)
    {
        var settings = Valid();
        var other = Guid.CreateVersion7();
        settings[$"Participants:{other}:Name"] = "Other";
        settings[$"Participants:{other}:Type"] = "Provider";
        settings[$"Participants:{other}:ClientId"] = clientId;
        settings[$"Participants:{other}:ClientSecret"] = Secret;

        Should.Throw<InvalidOperationException>(() => Read(settings, development: false)).Message.ShouldContain(clientId);
    }

    [Fact]
    public void ParticipantIdentifierUsedTwice_read_stopsTheStart()
    {
        var settings = Valid();
        settings[$"Participants:{Guid.Parse(Bank):N}:Name"] = "Copy";
        settings[$"Participants:{Guid.Parse(Bank):N}:Type"] = "Provider";

        Should.Throw<InvalidOperationException>(() => Read(settings, development: false)).Message.ShouldContain(Bank);
    }

    [Theory]
    [InlineData("Participants:bank:Name", "bank")]
    [InlineData("Participants:00000000-0000-0000-0000-000000000000:Name", "00000000")]
    public void ParticipantWithoutIdentifier_read_stopsTheStart(string name, string expected)
    {
        var settings = Valid();
        settings[name] = "Someone";

        Should.Throw<InvalidOperationException>(() => Read(settings, development: false)).Message.ShouldContain(expected);
    }

    [Fact]
    public void Development_withoutKeys_startsOverHttp()
    {
        var settings = Valid();
        settings.Remove("Identity:SigningKey");
        settings.Remove("Identity:EncryptionKey");
        settings["Identity:Issuer"] = "http://localhost:5100";
        settings["Identity:BackOffice:Address"] = "http://localhost:5200";

        var read = Read(settings, development: true);

        read.SigningKey.ShouldBeNull();
        read.EncryptionKey.ShouldBeNull();
        read.Issuer.ShouldBe(new Uri("http://localhost:5100/"));
    }

    [Fact]
    public void Development_withoutPasswords_doesNotStartEither()
    {
        var settings = Valid();
        settings.Remove("Identity:Users:admin:Password");

        Should.Throw<InvalidOperationException>(() => Read(settings, development: true)).Message.ShouldContain("Identity:Users:admin:Password");
    }

    private static Dictionary<string, string?> Valid() => new()
    {
        ["Identity:Issuer"] = "https://cashbridge.test",
        ["Identity:SigningKey"] = SigningKey,
        ["Identity:EncryptionKey"] = Convert.ToBase64String(new byte[32]),
        ["Identity:BackOffice:Address"] = "https://backoffice.test",
        ["Identity:BackOffice:ClientSecret"] = Secret,
        ["Identity:Users:admin:Role"] = "Admin",
        ["Identity:Users:admin:Password"] = Secret,
        [$"Participants:{Bank}:Name"] = "Demo Bank",
        [$"Participants:{Bank}:Type"] = "Provider",
        [$"Participants:{Bank}:ClientId"] = "demo-bank",
        [$"Participants:{Bank}:ClientSecret"] = Secret,
        ["Participants:019b6a00-0000-7000-8000-00000000000b:Name"] = "Demo Operator",
        ["Participants:019b6a00-0000-7000-8000-00000000000b:Type"] = "Operator",
    };

    private static IdentitySettings Read(Dictionary<string, string?> settings, bool development) =>
        IdentitySettings.Read(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), development);

    private static string NewSigningKey(int bits)
    {
        using var rsa = RSA.Create(bits);

        return Convert.ToBase64String(rsa.ExportPkcs8PrivateKey());
    }
}
