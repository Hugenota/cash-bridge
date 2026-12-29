using System.Net;
using System.Security.Claims;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Participants.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

public sealed class ClientCredentialsTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    [Fact]
    public async Task Token_issuedToProvider_carriesClientAndParticipantFromTheDatabase()
    {
        await using var host = Host(endpoints: app => app
            .MapGet("/probe/me", (ClaimsPrincipal user) => new { client = user.FindFirstValue("sub"), participant = user.GetParticipantId().Value })
            .RequireAuthorization(AccessPolicies.Partner));
        using var client = host.CreateClient();
        var bank = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        var other = await TokenAsync(client, "other-provider", OtherSecret);

        // An identifier sent by the caller must not matter.
        using var bankAnswer = await SendAsync(client, HttpMethod.Get, $"/probe/me?participant_id={OtherProvider.Value}", bank);
        using var otherAnswer = await SendAsync(client, HttpMethod.Get, "/probe/me", other);

        var body = await JsonAsync(bankAnswer);
        body.GetProperty("client").GetString().ShouldBe(TestIdentity.BankClientId);
        body.GetProperty("participant").GetGuid().ShouldBe(TestIdentity.Bank.Value);
        (await JsonAsync(otherAnswer)).GetProperty("participant").GetGuid().ShouldBe(OtherProvider.Value);
    }

    [Fact]
    public async Task Token_issued_livesTenMinutes()
    {
        await using var host = PartnerHost();
        using var client = host.CreateClient();
        using var response = await RequestTokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        var answer = await JsonAsync(response);
        answer.GetProperty("expires_in").GetInt32().ShouldBeInRange(595, 600);
        var token = answer.GetProperty("access_token").GetString();

        Api.Clock.Advance(TimeSpan.FromMinutes(9));
        using var before = await SendAsync(client, HttpMethod.Get, "/probe", token);
        Api.Clock.Advance(TimeSpan.FromMinutes(2));
        using var after = await SendAsync(client, HttpMethod.Get, "/probe", token);

        before.StatusCode.ShouldBe(HttpStatusCode.OK);
        after.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WrongSecretOrUnknownClient_asksForToken_isRefused()
    {
        using var wrongSecret = await RequestTokenAsync(Client, TestIdentity.BankClientId, OtherSecret);
        using var unknownClient = await RequestTokenAsync(Client, "nobody", OtherSecret);

        wrongSecret.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        unknownClient.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await JsonAsync(wrongSecret)).GetProperty("error").GetString().ShouldBe("invalid_client");
        (await JsonAsync(unknownClient)).GetProperty("error").GetString().ShouldBe("invalid_client");
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("device.operate")]
    [InlineData("partner.transactions admin")]
    [InlineData("unheard")]
    [InlineData(null)]
    public async Task ScopeThatPartnerDoesNotHave_requested_isRefused(string? scope)
    {
        using var response = await RequestTokenAsync(Client, TestIdentity.BankClientId, TestIdentity.BankSecret, scope);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldNotContain("access_token");
    }

    [Fact]
    public async Task BackOfficeClient_asksWithoutUser_isRefused()
    {
        using var response = await RequestTokenAsync(Client, TestIdentity.BackOfficeClientId, TestIdentity.BackOfficeSecret, "admin");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Operator_usesProviderEndpoint_getsForbidden()
    {
        await using var host = Host(endpoints: app =>
        {
            app.MapGet("/probe/partner", () => Results.Ok()).RequireAuthorization(AccessPolicies.Partner);
            app.MapGet("/probe/provider", () => Results.Ok()).RequireAuthorization(AccessPolicies.Provider);
        });
        using var client = host.CreateClient();
        var operatorToken = await TokenAsync(client, "operator", OperatorSecret);
        var providerToken = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);

        (await StatusAsync(client, "/probe/partner", operatorToken)).ShouldBe(HttpStatusCode.OK);
        (await StatusAsync(client, "/probe/provider", operatorToken)).ShouldBe(HttpStatusCode.Forbidden);
        (await StatusAsync(client, "/probe/provider", providerToken)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SecretChangedInConfiguration_restarted_oldSecretAndOldTokensStopWorking()
    {
        string oldToken;
        await using (var before = PartnerHost())
        {
            using var client = before.CreateClient();
            oldToken = await TokenAsync(client, "other-provider", OtherSecret);
            (await StatusAsync(client, "/probe", oldToken)).ShouldBe(HttpStatusCode.OK);
        }

        var settings = Extras();
        var newSecret = TestIdentity.NewSecret();
        settings[$"Participants:{OtherProvider.Value}:ClientSecret"] = newSecret;
        await using var after = PartnerHost(settings);
        using var clientAfter = after.CreateClient();

        (await StatusAsync(clientAfter, "/probe", oldToken)).ShouldBe(HttpStatusCode.Unauthorized);
        using var refused = await RequestTokenAsync(clientAfter, "other-provider", OtherSecret);
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await StatusAsync(clientAfter, "/probe", await TokenAsync(clientAfter, "other-provider", newSecret))).ShouldBe(HttpStatusCode.OK);
        (await ActionsAsync()).ShouldContain($"configuration client.secret_changed other-provider");
    }

    [Fact]
    public async Task Restart_withoutChanges_keepsTokensAndRecordsNothing()
    {
        string token;
        await using (var before = PartnerHost())
        {
            using var client = before.CreateClient();
            token = await TokenAsync(client, "other-provider", OtherSecret);
        }

        var recorded = await ActionsAsync();
        await using var after = PartnerHost();
        using var clientAfter = after.CreateClient();

        (await StatusAsync(clientAfter, "/probe", token)).ShouldBe(HttpStatusCode.OK);
        (await ActionsAsync()).ShouldBe(recorded);
    }

    [Fact]
    public async Task ParticipantRemovedFromConfiguration_restarted_losesAccessButStaysKnown()
    {
        string token;
        await using (var before = PartnerHost())
        {
            using var client = before.CreateClient();
            token = await TokenAsync(client, "other-provider", OtherSecret);
        }

        // The host without the extra participants.
        await using var after = PartnerHost([]);
        using var clientAfter = after.CreateClient();

        (await StatusAsync(clientAfter, "/probe", token)).ShouldBe(HttpStatusCode.Unauthorized);
        using var refused = await RequestTokenAsync(clientAfter, "other-provider", OtherSecret);
        refused.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await using var scope = after.Services.CreateAsyncScope();
        var known = await scope.ServiceProvider.GetRequiredService<IParticipantDirectory>().FindAsync(OtherProvider, CancellationToken);
        known.ShouldNotBeNull().Name.ShouldBe("Other Provider");
        (await ActionsAsync()).ShouldContain("configuration client.removed other-provider");
    }

    [Fact]
    public async Task TwoHosts_startedTogether_createEverythingOnce()
    {
        await using var first = PartnerHost();
        await using var second = PartnerHost();

        await Task.WhenAll(
            Task.Run(() => first.CreateClient().Dispose(), CancellationToken),
            Task.Run(() => second.CreateClient().Dispose(), CancellationToken));

        (await ActionsAsync()).ShouldBeUnique();
    }

    [Fact]
    public async Task Secrets_afterIssuingTokens_areNotStoredInTheDatabase()
    {
        await using var host = PartnerHost();
        using var client = host.CreateClient();
        var token = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);

        var content = await DumpAsync();

        content.ShouldContain(TestIdentity.BankClientId);
        foreach (var secret in new[] { TestIdentity.BankSecret, TestIdentity.BackOfficeSecret, TestIdentity.AdminPassword, OtherSecret, token })
        {
            content.ShouldNotContain(secret);
        }
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> PartnerHost(Dictionary<string, string?>? settings = null) =>
        Host(settings, app => app.MapGet("/probe", () => Results.Ok()).RequireAuthorization(AccessPolicies.Partner));

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path, string token)
    {
        using var response = await SendAsync(client, HttpMethod.Get, path, token);

        return response.StatusCode;
    }

    private async Task<List<string>> ActionsAsync() =>
        await ReadAsync("SELECT actor || ' ' || action || ' ' || target FROM participants.admin_actions ORDER BY id");

    private async Task<string> DumpAsync()
    {
        var tables = await ReadAsync("SELECT format('%I.%I', schemaname, tablename) FROM pg_tables WHERE schemaname = 'participants'");
        var rows = new List<string>();
        foreach (var table in tables)
        {
            rows.AddRange(await ReadAsync($"SELECT t::text FROM {table} t"));
        }

        return string.Join('\n', rows);
    }

    private async Task<List<string>> ReadAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        var rows = new List<string>();
        while (await reader.ReadAsync(CancellationToken))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    [Fact]
    public async Task ClientIdWithNullCharacter_sentInTheHeader_isMistakeOfTheClient()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token");
        request.Headers.Authorization = new("Basic", Convert.ToBase64String("demo%00bank:secret"u8));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" });

        using var response = await Client.SendAsync(request, CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe("invalid_request");
    }
}
