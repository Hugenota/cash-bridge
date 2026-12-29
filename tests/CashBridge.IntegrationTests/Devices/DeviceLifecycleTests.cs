using System.Net;
using System.Security.Cryptography;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

public sealed class DeviceLifecycleTests(PostgresFixture postgres) : DeviceTest(postgres)
{
    [Fact]
    public async Task Device_suspended_startsNothingNewButReportsResultsWithTheSameToken()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);

        await AdminDoesAsync(device, "suspend");
        (await CallAsync(NewWork, token)).ShouldBe(HttpStatusCode.Forbidden);
        (await CallAsync(Result, token)).ShouldBe(HttpStatusCode.OK);
        (await CallAsync(Result, await DeviceTokenAsync(device, key))).ShouldBe(HttpStatusCode.OK, "also with a new token");

        await AdminDoesAsync(device, "activate");
        (await CallAsync(NewWork, token)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Operator_suspended_stopsNewWorkOfItsDevices()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);

        using (var response = await AdminAsync(HttpMethod.Post, $"/admin/participants/{Operator.Value}/suspend"))
        {
            response.EnsureSuccessStatusCode();
        }

        (await CallAsync(NewWork, token)).ShouldBe(HttpStatusCode.Forbidden);
        (await CallAsync(Result, token)).ShouldBe(HttpStatusCode.OK);
        (await FindAsync(device))!.IsActive.ShouldBeFalse();
    }

    [Fact]
    public async Task Key_revoked_endsTokensAndIsNeverAcceptedAgain()
    {
        using var key = NewKey();
        using var newKey = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);

        await AdminDoesAsync(device, "revoke-key");

        (await CallAsync(Result, token)).ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldNotGetTokenAsync(device, key);
        (await FindAsync(device))!.IsActive.ShouldBeFalse();
        var code = await CreateCodeAsync(device);
        using var again = await RegisterAsync(code, key);
        await ShouldBeRefusedAsync(again, HttpStatusCode.BadRequest, "public_key_invalid");
        using var replacement = await RegisterAsync(code, newKey);
        replacement.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CallAsync(NewWork, await DeviceTokenAsync(device, newKey))).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Key_replacedByTheDevice_stopsTheOldKeyAndItsTokens()
    {
        using var key = NewKey();
        using var newKey = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);

        using var response = await ReplaceKeyAsync(key, newKey, token);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync(NewWork, token)).ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldNotGetTokenAsync(device, key);
        var newToken = await DeviceTokenAsync(device, newKey);
        (await CallAsync(NewWork, newToken)).ShouldBe(HttpStatusCode.OK);

        using var repeated = await ReplaceKeyAsync(newKey, newKey, newToken);
        repeated.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await CallAsync(NewWork, newToken)).ShouldBe(HttpStatusCode.OK, "the key did not change");
        using var back = await ReplaceKeyAsync(newKey, key, newToken);
        await ShouldBeRefusedAsync(back, HttpStatusCode.BadRequest, "public_key_invalid");
    }

    /// <summary>A token is enough to work for ten minutes, but not to become the device for good.</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("the new key")]
    [InlineData("the current key, but something else")]
    [InlineData("not base64")]
    public async Task KeyReplacement_withoutSignatureOfTheCurrentKey_isRefused(string signedWith)
    {
        using var key = NewKey();
        using var thief = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var stolen = await DeviceTokenAsync(device, key);
        var signature = signedWith switch
        {
            "nothing" => null,
            "the new key" => Convert.ToBase64String(thief.SignData(thief.ExportSubjectPublicKeyInfo(), HashAlgorithmName.SHA256)),
            "not base64" => "?",
            _ => Convert.ToBase64String(key.SignData(key.ExportSubjectPublicKeyInfo(), HashAlgorithmName.SHA256)),
        };

        using var response = await SendAsync(HttpMethod.Put, "/v1/device/key", new { publicKey = PublicPart(thief), signature }, stolen);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, signedWith == "nothing" ? "invalid_request" : "signature_invalid");
        (await CallAsync(NewWork, stolen)).ShouldBe(HttpStatusCode.OK);
        await ShouldNotGetTokenAsync(device, thief);
    }

    /// <summary>The access is given before the device is saved, so a failure between them leaves a pending device with access.</summary>
    [Fact]
    public async Task AccessLeftByInterruptedRegistration_revoked_ends()
    {
        using var key = NewKey();
        var device = await CreateDeviceAsync();
        await using (var scope = Server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDeviceClients>()
                .SetKeyAsync(new DeviceId(device), key.ExportSubjectPublicKeyInfo(), CancellationToken);
        }

        var token = await DeviceTokenAsync(device, key);

        await AdminDoesAsync(device, "revoke-key");

        (await CallAsync(Result, token)).ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldNotGetTokenAsync(device, key);
    }

    [Fact]
    public async Task SuspendedDevice_replacesKey_isForbidden()
    {
        using var key = NewKey();
        using var newKey = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);
        await AdminDoesAsync(device, "suspend");

        using var response = await ReplaceKeyAsync(key, newKey, token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("activate")]
    [InlineData("revoke-key")]
    [InlineData("registration-code")]
    public async Task Device_retired_losesAccessForGood(string action)
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);
        var token = await DeviceTokenAsync(device, key);

        await AdminDoesAsync(device, "retire");
        await AdminDoesAsync(device, "retire");

        (await CallAsync(Result, token)).ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldNotGetTokenAsync(device, key);
        using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/{action}");
        await ShouldBeRefusedAsync(response, HttpStatusCode.Conflict, "invalid_transition");
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("activate")]
    public async Task DeviceWithoutKey_changed_isRefused(string action)
    {
        var device = await CreateDeviceAsync();

        using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/{action}");

        await ShouldBeRefusedAsync(response, HttpStatusCode.Conflict, "invalid_transition");
    }

    [Theory]
    [InlineData("suspend")]
    [InlineData("registration-code")]
    public async Task UnknownDevice_changed_isNotFound(string action)
    {
        using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{Guid.NewGuid()}/{action}");

        await ShouldBeRefusedAsync(response, HttpStatusCode.NotFound, "device_not_found");
    }

    [Fact]
    public async Task DeviceRetiredBeforeRegistration_registered_isRefused()
    {
        using var key = NewKey();
        var device = await CreateDeviceAsync();
        var code = await CreateCodeAsync(device);
        await AdminDoesAsync(device, "retire");

        using var response = await RegisterAsync(code, key);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "registration_code_invalid");
    }

    [Fact]
    public async Task EveryChange_made_isRecordedOnce()
    {
        using var key = NewKey();
        using var newKey = NewKey();
        var device = await RegisteredDeviceAsync(key);
        using (await ReplaceKeyAsync(key, newKey, await DeviceTokenAsync(device, key)))
        {
        }

        foreach (var action in new[] { "suspend", "suspend", "activate", "revoke-key", "retire" })
        {
            await AdminDoesAsync(device, action);
        }

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT string_agg(actor || ' ' || action, ',' ORDER BY id) FROM devices.device_actions WHERE device_id = $1", connection)
        {
            Parameters = { new() { Value = device } },
        };
        (await command.ExecuteScalarAsync(CancellationToken)).ShouldBe(string.Join(',',
            "admin created", "admin code_issued", "device registered", "device key_replaced",
            "admin suspended", "admin activated", "admin key_revoked", "admin retired"));
    }

    [Fact]
    public async Task Directory_searched_returnsWhatOtherModulesNeed()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);

        var info = (await FindAsync(device))!;

        (info.Id, info.OperatorId, info.OperatorName, info.Type).ShouldBe((new DeviceId(device), Operator, "Operator <script>", DeviceType.Atm));
        (info.Address, info.IsActive, info.Capabilities).ShouldBe(("1 Test Street", true, new DeviceCapabilities(true, false, true)));
        info.Currencies.ShouldBe([Currency.PLN, Currency.EUR]);
        (await FindAsync(Guid.NewGuid())).ShouldBeNull();
    }

    private async Task<DeviceInfo?> FindAsync(Guid device)
    {
        await using var scope = Server.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IDeviceDirectory>().FindAsync(new DeviceId(device), CancellationToken);
    }

    private async Task ShouldNotGetTokenAsync(Guid device, System.Security.Cryptography.ECDsa key)
    {
        using var response = await RequestTokenAsync(Assertion(device, new ECDsaSecurityKey(key)));

        response.StatusCode.ShouldBeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized);
    }
}
