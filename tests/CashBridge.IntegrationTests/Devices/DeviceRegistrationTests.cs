using System.Net;
using System.Security.Cryptography;
using CashBridge.IntegrationTests.Infrastructure;
using Npgsql;

namespace CashBridge.IntegrationTests.Devices;

public sealed class DeviceRegistrationTests(PostgresFixture postgres) : DeviceTest(postgres)
{
    [Fact]
    public async Task NewDevice_registered_getsTokenAndSeesItself()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);

        using var response = await SendAsync(HttpMethod.Get, "/v1/device", null, await DeviceTokenAsync(device, key));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var view = await JsonAsync(response);
        view.GetProperty("id").GetGuid().ShouldBe(device);
        view.GetProperty("operatorName").GetString().ShouldBe("Operator <script>");
        view.GetProperty("address").GetString().ShouldBe("1 Test Street");
        view.GetProperty("type").GetString().ShouldBe("Atm");
        view.GetProperty("currencies").EnumerateArray().Select(currency => currency.GetString()).ShouldBe(["PLN", "EUR"]);
        view.GetProperty("capabilities").GetProperty("canDispense").GetBoolean().ShouldBeTrue();
        view.GetProperty("capabilities").GetProperty("canAccept").GetBoolean().ShouldBeFalse();
        view.GetProperty("isActive").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Devices_listed_showStateAndNoSecrets()
    {
        using var key = NewKey();
        var registered = await RegisteredDeviceAsync(key);
        var waiting = await CreateDeviceAsync();
        await CreateCodeAsync(waiting);

        using var response = await SendAsync(HttpMethod.Get, "/admin/devices", null, await StaffTokenAsync("adam", StaffPassword));

        var devices = (await JsonAsync(response)).EnumerateArray().ToDictionary(view => view.GetProperty("id").GetGuid());
        devices[registered].GetProperty("state").GetString().ShouldBe("Active");
        devices[registered].GetProperty("keyId").GetString().ShouldNotBeNullOrEmpty();
        devices[waiting].GetProperty("state").GetString().ShouldBe("Pending");
        devices[waiting].GetProperty("keyId").GetString().ShouldBeNull();
        devices[waiting].EnumerateObject().Select(property => property.Name).ShouldBe(
            ["id", "operatorId", "type", "address", "capabilities", "currencies", "state", "keyId"], ignoreOrder: true);
    }

    [Fact]
    public async Task Code_usedAgainWithAnotherKey_isRefusedAndTheFirstKeyStays()
    {
        using var key = NewKey();
        using var stranger = NewKey();
        var device = await CreateDeviceAsync();
        var code = await CreateCodeAsync(device);
        (await RegisterAsync(code, key)).Dispose();

        using var second = await RegisterAsync(code, stranger);

        await ShouldBeRefusedAsync(second, HttpStatusCode.BadRequest, "registration_code_invalid");
        await DeviceTokenAsync(device, key);
    }

    [Fact]
    public async Task Registration_repeatedAfterLostAnswer_returnsTheSame()
    {
        using var key = NewKey();
        var device = await CreateDeviceAsync();
        var code = await CreateCodeAsync(device);
        (await RegisterAsync(code, key)).Dispose();
        var token = await DeviceTokenAsync(device, key);

        using var repeated = await RegisterAsync(code, key);

        repeated.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await JsonAsync(repeated)).GetProperty("deviceId").GetGuid().ShouldBe(device);
        (await CallAsync(NewWork, token)).ShouldBe(HttpStatusCode.OK, "nothing changed, so the token still works");
    }

    [Fact]
    public async Task Code_usedByManyKeysAtOnce_registersExactlyOne()
    {
        var device = await CreateDeviceAsync();
        var code = await CreateCodeAsync(device);
        var keys = Enumerable.Range(0, 10).Select(_ => NewKey()).ToList();

        var answers = await Task.WhenAll(keys.Select(key => RegisterAsync(code, key)));

        answers.Count(answer => answer.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        answers.Count(answer => answer.StatusCode == HttpStatusCode.BadRequest).ShouldBe(9);
        var winner = keys[Array.FindIndex(answers, answer => answer.StatusCode == HttpStatusCode.OK)];
        await DeviceTokenAsync(device, winner);
        answers.ToList().ForEach(answer => answer.Dispose());
        keys.ForEach(key => key.Dispose());
    }

    [Theory]
    [InlineData(14, HttpStatusCode.OK)]
    [InlineData(15, HttpStatusCode.BadRequest)]
    public async Task Code_usedLater_worksForFifteenMinutes(int minutes, HttpStatusCode status)
    {
        using var key = NewKey();
        var code = await CreateCodeAsync(await CreateDeviceAsync());
        Api.Clock.Advance(TimeSpan.FromMinutes(minutes));

        using var response = await RegisterAsync(code, key);

        response.StatusCode.ShouldBe(status);
    }

    [Fact]
    public async Task NewCode_issued_replacesTheOldOne()
    {
        using var key = NewKey();
        var device = await CreateDeviceAsync();
        var old = await CreateCodeAsync(device);
        var current = await CreateCodeAsync(device);

        using var first = await RegisterAsync(old, key);
        using var second = await RegisterAsync(current, key);

        await ShouldBeRefusedAsync(first, HttpStatusCode.BadRequest, "registration_code_invalid");
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CodeForDeviceWithKey_requested_isRefused()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);

        using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/registration-code");

        await ShouldBeRefusedAsync(response, HttpStatusCode.Conflict, "invalid_transition");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAA")]
    [InlineData("P-384")]
    [InlineData("RSA")]
    [InlineData("trailing")]
    public async Task UnusableKey_registered_isRefusedAndTheCodeStays(string kind)
    {
        using var key = NewKey();
        using var longer = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var rsa = RSA.Create(2048);
        var code = await CreateCodeAsync(await CreateDeviceAsync());

        using var refused = await RegisterAsync(code, kind switch
        {
            "P-384" => PublicPart(longer),
            "RSA" => PublicPart(rsa),
            "trailing" => Convert.ToBase64String([.. key.ExportSubjectPublicKeyInfo(), 0]),
            _ => kind,
        });
        using var accepted = await RegisterAsync(code, key);

        await ShouldBeRefusedAsync(refused, HttpStatusCode.BadRequest, "public_key_invalid");
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task KeyOfAnotherDevice_registered_isRefused()
    {
        using var key = NewKey();
        await RegisteredDeviceAsync(key);

        using var response = await RegisterAsync(await CreateCodeAsync(await CreateDeviceAsync()), key);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, "public_key_invalid");
    }

    [Fact]
    public async Task Code_stored_onlyAsHash()
    {
        var code = await CreateCodeAsync(await CreateDeviceAsync());

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT string_agg(d::text, '') FROM devices.devices d", connection);

        ((string)(await command.ExecuteScalarAsync(CancellationToken))!).ShouldNotContain(code);
        code.Length.ShouldBeGreaterThanOrEqualTo(22, "at least 128 random bits");
    }

    [Theory]
    [InlineData("bank", "1 Test Street", "operator_not_found")]
    [InlineData("nobody", "1 Test Street", "operator_not_found")]
    [InlineData("operator", " ", "address_invalid")]
    [InlineData("operator", "1 Test\nStreet", "address_invalid")]
    [InlineData("operator", "long", "address_invalid")]
    public async Task WrongDescription_sent_createsNoDevice(string owner, string address, string code)
    {
        var id = owner switch { "bank" => TestIdentity.Bank.Value, "nobody" => Guid.NewGuid(), _ => Operator.Value };

        using var response = await AdminAsync(
            HttpMethod.Post, "/admin/devices", Description(id, address == "long" ? new string('x', 301) : address));

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, code);
        using var list = await AdminAsync(HttpMethod.Get, "/admin/devices");
        (await JsonAsync(list)).GetArrayLength().ShouldBe(0);
    }

    [Theory]
    [InlineData("Atm", new string[0], "currencies_invalid")]
    [InlineData("Atm", new[] { "PLN", "PLN" }, "currencies_invalid")]
    [InlineData("Atm", new[] { "USD" }, "invalid_request")]
    [InlineData("Toaster", new[] { "PLN" }, "invalid_request")]
    [InlineData(7, new[] { "PLN" }, "invalid_request")]
    public async Task WrongTypeOrCurrencies_sent_createNoDevice(object type, string[] currencies, string code)
    {
        using var response = await AdminAsync(HttpMethod.Post, "/admin/devices", new
        {
            operatorId = Operator.Value,
            type,
            address = "1 Test Street",
            capabilities = new { canDispense = true, canAccept = false, canDisplayCode = true },
            currencies,
        });

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/registration-code")]
    [InlineData("/suspend")]
    [InlineData("/activate")]
    [InlineData("/revoke-key")]
    [InlineData("/retire")]
    public async Task EmployeeWithoutAdminRole_changesDevices_isForbidden(string action)
    {
        var device = await CreateDeviceAsync();
        var token = await StaffTokenAsync("olga", StaffPassword);

        using var response = await SendAsync(
            HttpMethod.Post, action.Length == 0 ? "/admin/devices" : $"/admin/devices/{device}{action}", Description(), token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ManyCodesTriedFromOneAddress_sent_areLimited()
    {
        using var key = NewKey();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 31; i++)
        {
            using var response = await RegisterAsync($"guess-{i}", key);
            statuses.Add(response.StatusCode);
        }

        statuses.Take(30).ShouldAllBe(status => status == HttpStatusCode.BadRequest);
        statuses[^1].ShouldBe(HttpStatusCode.TooManyRequests);
    }
}
