using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Participants;
using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>Runs the API with an operator, and with two endpoints that stand for the later work of a device.</summary>
public abstract class DeviceTest(PostgresFixture postgres) : IdentityTest(postgres), IAsyncLifetime
{
    protected const string NewWork = "/v1/device/probe/new-work";
    protected const string Result = "/v1/device/probe/result";
    private const string Issuer = "https://cashbridge.test/";

    private WebApplicationFactory<Program> _server = null!;
    private string? _adminToken;

    protected WebApplicationFactory<Program> Server { get; private set; } = null!;

    protected HttpClient Caller { get; private set; } = null!;

    public new async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        Server = Host(Settings(), app =>
        {
            app.MapPost(NewWork, () => Results.Ok()).RequireAuthorization(DevicePolicies.ActiveDevice);
            app.MapPost(Result, () => Results.Ok()).RequireAuthorization(AccessPolicies.Device);
        });
        _server = Server;
        Caller = Browser(Server);
    }

    /// <summary>The settings of the main host.</summary>
    protected virtual Dictionary<string, string?> Settings() => Extras();

    /// <summary>Sends the next requests to another host. The caller disposes it.</summary>
    protected void UseServer(WebApplicationFactory<Program> server)
    {
        _server = server;
        Caller.Dispose();
        Caller = Browser(server);
    }

    public new async ValueTask DisposeAsync()
    {
        Caller.Dispose();
        await Server.DisposeAsync();
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected static object Description(Guid? operatorId = null, string address = "1 Test Street") => new
    {
        operatorId = operatorId ?? Operator.Value,
        type = "Atm",
        address,
        capabilities = new { canDispense = true, canAccept = false, canDisplayCode = true },
        currencies = new[] { "PLN", "EUR" },
    };

    protected async Task<HttpResponseMessage> AdminAsync(HttpMethod method, string path, object? body = null)
    {
        _adminToken ??= await StaffTokenAsync(TestIdentity.AdminName, TestIdentity.AdminPassword);

        return await SendAsync(method, path, body, _adminToken);
    }

    protected async Task AdminDoesAsync(Guid device, string action)
    {
        using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/{action}");
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent, action);
    }

    protected async Task<string> StaffTokenAsync(string user, string password)
    {
        // A browser of its own, because a second person cannot sign in over the first one.
        using var browser = Browser(_server);

        return (await new BackOfficeSession(browser).SignInAsync(user, password)).GetProperty("access_token").GetString()!;
    }

    protected async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, string? token)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);

        return await Caller.SendAsync(request, CancellationToken);
    }

    protected async Task<Guid> CreateDeviceAsync()
    {
        using var response = await AdminAsync(HttpMethod.Post, "/admin/devices", Description());
        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await JsonAsync(response)).GetProperty("id").GetGuid();
    }

    protected async Task<string> CreateCodeAsync(Guid device)
    {
        using var response = await AdminAsync(HttpMethod.Post, $"/admin/devices/{device}/registration-code");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await JsonAsync(response)).GetProperty("code").GetString()!;
    }

    protected static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    protected static string PublicPart(AsymmetricAlgorithm key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>The device proves with its current key that the change is its own wish.</summary>
    protected Task<HttpResponseMessage> ReplaceKeyAsync(ECDsa currentKey, AsymmetricAlgorithm newKey, string token) =>
        SendAsync(
            HttpMethod.Put,
            "/v1/device/key",
            new
            {
                publicKey = PublicPart(newKey),
                signature = Convert.ToBase64String(currentKey.SignData(newKey.ExportSubjectPublicKeyInfo(), HashAlgorithmName.SHA256)),
            },
            token);

    protected Task<HttpResponseMessage> RegisterAsync(string code, AsymmetricAlgorithm key) => RegisterAsync(code, PublicPart(key));

    protected Task<HttpResponseMessage> RegisterAsync(string code, string publicKey) =>
        SendAsync(HttpMethod.Post, "/v1/device/registration", new { code, publicKey }, token: null);

    /// <summary>Goes the whole way: an administrator adds the device, and the device registers its key.</summary>
    protected async Task<Guid> RegisteredDeviceAsync(ECDsa key)
    {
        var device = await CreateDeviceAsync();
        using var response = await RegisterAsync(await CreateCodeAsync(device), key);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return device;
    }

    /// <summary>The proof that a device is asked for, right in every detail unless the test changes it.</summary>
    protected string Assertion(Guid device, SecurityKey key, Action<SecurityTokenDescriptor>? change = null)
    {
        var now = Api.Clock.GetUtcNow().UtcDateTime;
        var descriptor = new SecurityTokenDescriptor
        {
            TokenType = "client-authentication+jwt",
            Issuer = device.ToString(),
            Audience = Issuer,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(1),
            Claims = new Dictionary<string, object> { ["sub"] = device.ToString(), ["jti"] = Guid.NewGuid().ToString() },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256),
        };
        change?.Invoke(descriptor);

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    protected async Task<HttpResponseMessage> RequestTokenAsync(string assertion, string? scope = "device.operate")
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = assertion,
        };
        if (scope is not null)
        {
            form["scope"] = scope;
        }

        using var content = new FormUrlEncodedContent(form);

        return await Caller.PostAsync(new Uri("/connect/token", UriKind.Relative), content, CancellationToken);
    }

    protected async Task<string> DeviceTokenAsync(Guid device, ECDsa key)
    {
        using var response = await RequestTokenAsync(Assertion(device, new ECDsaSecurityKey(key)));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));

        return (await JsonAsync(response)).GetProperty("access_token").GetString()!;
    }

    protected async Task<HttpStatusCode> CallAsync(string path, string token)
    {
        using var response = await SendAsync(HttpMethod.Post, path, null, token);

        return response.StatusCode;
    }

    protected static async Task ShouldBeRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe(code);
    }
}
