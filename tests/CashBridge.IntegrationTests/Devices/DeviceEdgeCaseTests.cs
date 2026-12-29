using System.Net;
using System.Security.Cryptography;
using System.Text;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>Requests sent at the same moment, and data that no correct device or administrator sends.</summary>
public sealed class DeviceEdgeCaseTests(PostgresFixture postgres) : DeviceTest(postgres)
{
    [Theory]
    [InlineData("replace")]
    [InlineData("revoke-key")]
    public async Task TokensRequestedWhileTheKeyEnds_afterTheChange_doNotWork(string change)
    {
        for (var round = 1; round <= 4; round++)
        {
            using var key = NewKey();
            using var newKey = NewKey();
            var device = await RegisteredDeviceAsync(key);
            var token = await DeviceTokenAsync(device, key);
            var proofs = Enumerable.Range(0, 5).Select(_ => Assertion(device, new ECDsaSecurityKey(key))).ToList();

            var requests = proofs.Select(async (proof, number) =>
            {
                await Task.Delay(number * 4, CancellationToken);
                using var response = await RequestTokenAsync(proof);
                ((int)response.StatusCode).ShouldBeLessThan(500);

                return response.IsSuccessStatusCode ? (await JsonAsync(response)).GetProperty("access_token").GetString() : null;
            }).ToList();
            using var changed = change == "replace"
                ? await SendAsync(HttpMethod.Put, "/v1/device/key", new { publicKey = PublicPart(newKey) }, token)
                : await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/{change}");
            changed.StatusCode.ShouldBe(HttpStatusCode.NoContent);

            foreach (var stolen in (await Task.WhenAll(requests)).OfType<string>().Append(token))
            {
                (await CallAsync(Result, stolen)).ShouldBe(HttpStatusCode.Unauthorized);
            }

            // The limit of 30 attempts a minute from one address is not the subject here.
            Api.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(1, CancellationToken);
        }
    }

    /// <summary>The proof is verified with the old key, and only then the change ends. The test holds the change open to be sure of that.</summary>
    [Fact]
    public async Task KeyChangedAfterTheProofWasVerified_request_isRefused()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        await using var database = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var change = await database.BeginTransactionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE participants.oauth_clients SET concurrency_token = 'changed' WHERE client_id = $1", database, change);
        command.Parameters.AddWithValue(device.ToString());
        (await command.ExecuteNonQueryAsync(CancellationToken)).ShouldBe(1);

        var request = RequestTokenAsync(Assertion(device, new ECDsaSecurityKey(key)));
        (await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(1), CancellationToken))).ShouldNotBe(request);
        await change.CommitAsync(CancellationToken);

        using var response = await request;
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task SameKey_registeredByTwoDevicesAtOnce_belongsToOne()
    {
        for (var round = 1; round <= 5; round++)
        {
            using var key = NewKey();
            var codes = new[] { await CreateCodeAsync(await CreateDeviceAsync()), await CreateCodeAsync(await CreateDeviceAsync()) };

            var statuses = await Task.WhenAll(codes.Select(async code =>
            {
                using var response = await RegisterAsync(code, key);

                return response.StatusCode;
            }));

            statuses.Order().ShouldBe([HttpStatusCode.OK, HttpStatusCode.BadRequest]);
        }
    }

    [Theory]
    [InlineData("without exp")]
    [InlineData("without sub")]
    [InlineData("null character in jti")]
    [InlineData("null character in iss")]
    [InlineData("jti is an object")]
    [InlineData("not a token")]
    public async Task MalformedProof_sent_isMistakeOfTheDevice(string mistake)
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var right = new ECDsaSecurityKey(key);

        using var response = await RequestTokenAsync(mistake switch
        {
            "without exp" => Assertion(device, right, jwt => jwt.Expires = null),
            "without sub" => Assertion(device, right, jwt => jwt.Claims.Remove("sub")),
            "null character in jti" => Assertion(device, right, jwt => jwt.Claims["jti"] = "a\0b"),
            "null character in iss" => Assertion(device, right, jwt => jwt.Issuer = $"{device}\0"),
            "jti is an object" => Assertion(device, right, jwt => jwt.Claims["jti"] = new Dictionary<string, object> { ["a"] = 1 }),
            _ => "a.b.c",
        });

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task KeyOutsideTheCurve_registered_isRefused()
    {
        using var key = NewKey();
        var bytes = key.ExportSubjectPublicKeyInfo();
        bytes[^1] ^= 1;

        using var response = await RegisterAsync(await CreateCodeAsync(await CreateDeviceAsync()), Convert.ToBase64String(bytes));

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "public_key_invalid");
    }

    [Theory]
    [InlineData("\"capabilities\": {}")]
    [InlineData("\"capabilities\": null")]
    [InlineData("\"currencies\": [null]")]
    [InlineData("\"currencies\": null")]
    [InlineData("\"currencies\": [\"\"]")]
    [InlineData("\"address\": \"\\ud800\"")]
    [InlineData("\"address\": \"\\u0000\"")]
    [InlineData("\"operatorId\": \"\"")]
    [InlineData("\"type\": null")]
    public async Task DescriptionWithBrokenField_sent_isMistakeOfTheAdministrator(string field)
    {
        var name = field[..field.IndexOf(':', StringComparison.Ordinal)];
        var fields = new Dictionary<string, string>
        {
            ["\"operatorId\""] = $"\"operatorId\": \"{Operator.Value}\"",
            ["\"type\""] = "\"type\": \"Atm\"",
            ["\"address\""] = "\"address\": \"1 Test Street\"",
            ["\"capabilities\""] = "\"capabilities\": {\"canDispense\": true, \"canAccept\": false, \"canDisplayCode\": true}",
            ["\"currencies\""] = "\"currencies\": [\"PLN\"]",
            [name] = field,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/admin/devices");
        request.Headers.Authorization = new("Bearer", await StaffTokenAsync(TestIdentity.AdminName, TestIdentity.AdminPassword));
        request.Content = new StringContent($"{{{string.Join(',', fields.Values)}}}", Encoding.UTF8, "application/json");

        using var response = await Caller.SendAsync(request, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Device_changedByManyAdministratorsAtOnce_endsInOneStateWithItsAccess()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);
        var paths = new[] { "suspend", "activate", "retire", "revoke-key", "suspend", "retire" };

        var statuses = await Task.WhenAll(paths.Select(async path =>
        {
            using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/{path}");

            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.NoContent || status == HttpStatusCode.Conflict);
        using var list = await AdminAsync(HttpMethod.Get, "/admin/devices");
        (await JsonAsync(list)).EnumerateArray().Single().GetProperty("state").GetString().ShouldBe("Retired");
        (await CallAsync(Result, token)).ShouldBe(HttpStatusCode.Unauthorized);
        using var again = await RequestTokenAsync(Assertion(device, new ECDsaSecurityKey(key)));
        again.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }
}
