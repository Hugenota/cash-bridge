using System.Net;
using System.Security.Cryptography;
using System.Text;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Participants.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

public sealed class DeviceTokenTests(PostgresFixture postgres) : DeviceTest(postgres)
{
    [Theory]
    [InlineData("another key")]
    [InlineData("HS256 with the public key")]
    [InlineData("ES384")]
    [InlineData("no signature")]
    [InlineData("another audience")]
    [InlineData("another subject")]
    [InlineData("unknown device")]
    [InlineData("expired")]
    [InlineData("valid for a day")]
    [InlineData("without jti")]
    [InlineData("very long jti")]
    [InlineData("another type")]
    public async Task WrongProof_sent_givesNoToken(string mistake)
    {
        using var key = NewKey();
        using var stranger = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var now = Api.Clock.GetUtcNow().UtcDateTime;
        var right = new ECDsaSecurityKey(key);

        var assertion = mistake switch
        {
            "another key" => Assertion(device, new ECDsaSecurityKey(stranger)),
            "HS256 with the public key" => Assertion(device, right, jwt => jwt.SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key.ExportSubjectPublicKeyInfo()), SecurityAlgorithms.HmacSha256)),
            "ES384" => Assertion(device, right, jwt => jwt.SigningCredentials = new SigningCredentials(right, SecurityAlgorithms.EcdsaSha384)),
            "no signature" => Assertion(device, right, jwt => jwt.SigningCredentials = null),
            "another audience" => Assertion(device, right, jwt => jwt.Audience = "https://elsewhere.test/"),
            "another subject" => Assertion(device, right, jwt => jwt.Claims["sub"] = Guid.NewGuid().ToString()),
            "unknown device" => Assertion(Guid.NewGuid(), right),
            "expired" => Assertion(device, right, jwt =>
                (jwt.IssuedAt, jwt.NotBefore, jwt.Expires) = (now.AddMinutes(-10), now.AddMinutes(-10), now.AddMinutes(-6))),
            "valid for a day" => Assertion(device, right, jwt => jwt.Expires = now.AddDays(1)),
            "without jti" => Assertion(device, right, jwt => jwt.Claims.Remove("jti")),
            "very long jti" => Assertion(device, right, jwt => jwt.Claims["jti"] = new string('x', 101)),
            _ => Assertion(device, right, jwt => jwt.TokenType = "JWT"),
        };
        using var response = await RequestTokenAsync(assertion);

        response.IsSuccessStatusCode.ShouldBeFalse();
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldNotContain("access_token");
        response.StatusCode.ShouldBeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SameProof_sentManyTimesAtOnce_givesOneToken()
    {
        using var key = NewKey();
        var assertion = Assertion(await RegisteredDeviceAsync(key), new ECDsaSecurityKey(key));

        var statuses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var response = await RequestTokenAsync(assertion);

            return response.StatusCode;
        }));

        statuses.Count(status => status == HttpStatusCode.OK).ShouldBe(1);
        statuses.Count(status => status == HttpStatusCode.Unauthorized).ShouldBe(9);
    }

    [Fact]
    public async Task SameJti_ofTwoDevices_isNotARepetition()
    {
        using var key = NewKey();
        using var otherKey = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var other = await RegisteredDeviceAsync(otherKey);

        using var first = await RequestTokenAsync(Assertion(device, new ECDsaSecurityKey(key), jwt => jwt.Claims["jti"] = "1"));
        using var second = await RequestTokenAsync(Assertion(other, new ECDsaSecurityKey(otherKey), jwt => jwt.Claims["jti"] = "1"));

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("partner.transactions")]
    [InlineData("admin")]
    [InlineData("device.operate admin")]
    public async Task ScopeOfSomebodyElse_requested_isRefused(string? scope)
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);

        using var response = await RequestTokenAsync(Assertion(device, new ECDsaSecurityKey(key)), scope);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Partner_requestsScopeOfDevice_isRefused()
    {
        using var response = await RequestTokenAsync(Caller, TestIdentity.BankClientId, TestIdentity.BankSecret, "device.operate");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData(600, HttpStatusCode.OK)]
    [InlineData(601, HttpStatusCode.Unauthorized)]
    public async Task Token_usedLater_worksForTenMinutes(int seconds, HttpStatusCode status)
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);

        Api.Clock.Advance(TimeSpan.FromSeconds(seconds));

        (await CallAsync(NewWork, token)).ShouldBe(status);
    }

    [Fact]
    public async Task Device_callsAdministration_isForbidden()
    {
        using var key = NewKey();
        var token = await DeviceTokenAsync(await RegisteredDeviceAsync(key), key);

        using var response = await SendAsync(HttpMethod.Get, "/admin/devices", null, token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UsedProofs_cleaned_onlyWhenTheyCannotBeRepeated()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        await DeviceTokenAsync(device, key);
        var cleaner = Server.Services.GetServices<IHostedService>().OfType<TokenCleaner>().Single();

        await cleaner.CleanAsync(CancellationToken);
        (await CountProofsAsync()).ShouldBe(1);

        Api.Clock.Advance(TimeSpan.FromDays(2));
        await cleaner.CleanAsync(CancellationToken);
        (await CountProofsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task Logs_ofRegistrationAndToken_containNoSecretEvenInDetail()
    {
        using var log = new RecordingLoggerProvider();
        var settings = Extras();
        settings["Logging:LogLevel:Default"] = "Trace";
        settings["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
        settings["Logging:LogLevel:OpenIddict"] = "Trace";
        await using var host = Host(settings, services: services => services.AddLogging(logging => logging.AddProvider(log)));
        using var key = NewKey();
        UseServer(host);

        var device = await CreateDeviceAsync();
        var code = await CreateCodeAsync(device);
        (await RegisterAsync(code, key)).Dispose();
        var assertion = Assertion(device, new ECDsaSecurityKey(key));
        using var response = await RequestTokenAsync(assertion);
        var token = (await JsonAsync(response)).GetProperty("access_token").GetString()!;

        log.Messages.ShouldNotBeEmpty();
        foreach (var secret in new[] { code, assertion, token, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))) })
        {
            log.Messages.FirstOrDefault(message => message.Contains(secret, StringComparison.OrdinalIgnoreCase)).ShouldBeNull();
        }
    }

    private async Task<long> CountProofsAsync()
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM participants.used_client_assertions", connection);

        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }
}
