using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

public sealed class ParticipantAdministrationTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    [Fact]
    public async Task Participants_listed_showNoSecrets()
    {
        await using var host = Host();
        using var browser = Browser(host);

        using var response = await SendAsync(browser, HttpMethod.Get, "/admin/participants", await StaffTokenAsync(browser, "adam"));

        var participants = await JsonAsync(response);
        participants.EnumerateArray().Select(p => p.GetProperty("name").GetString()).ShouldContain("Operator <script>");
        var bank = participants.EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == TestIdentity.Bank.Value);
        bank.EnumerateObject().Select(property => property.Name).ShouldBe(["id", "name", "type", "clientId", "isActive"], ignoreOrder: true);
        bank.GetProperty("type").GetString().ShouldBe("Provider");
        bank.GetProperty("isActive").GetBoolean().ShouldBeTrue();
    }

    [Theory]
    [InlineData("adam")]
    [InlineData("olga")]
    public async Task UserWithoutAdminRole_suspends_getsForbiddenAndNothingChanges(string user)
    {
        await using var host = Host();
        using var browser = Browser(host);

        using var response = await SendAsync(
            browser, HttpMethod.Post, $"/admin/participants/{TestIdentity.Bank.Value}/suspend", await StaffTokenAsync(browser, user));

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await FindAsync(host, TestIdentity.Bank))!.IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task Admin_suspendsAndActivates_modulesSeeItAndEveryChangeIsRecordedOnce()
    {
        await using var host = Host();
        using var browser = Browser(host);
        var token = await AdminTokenAsync(browser);

        foreach (var (action, active) in new[] { ("suspend", false), ("suspend", false), ("activate", true) })
        {
            using var response = await SendAsync(browser, HttpMethod.Post, $"/admin/participants/{OtherProvider.Value}/{action}", token);
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await FindAsync(host, OtherProvider))!.IsActive.ShouldBe(active);
        }

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT string_agg(actor || ' ' || action || ' ' || target, ',' ORDER BY id) FROM participants.admin_actions WHERE actor <> 'configuration'", connection);
        (await command.ExecuteScalarAsync(CancellationToken))
            .ShouldBe($"admin participant.suspended {OtherProvider.Value},admin participant.activated {OtherProvider.Value}");
    }

    [Fact]
    public async Task SuspendedParticipant_afterRestart_staysSuspended()
    {
        await using (var before = Host())
        {
            using var browser = Browser(before);
            using var response = await SendAsync(
                browser, HttpMethod.Post, $"/admin/participants/{OtherProvider.Value}/suspend", await AdminTokenAsync(browser));
        }

        await using var after = Host();

        (await FindAsync(after, OtherProvider))!.IsActive.ShouldBeFalse();
    }

    [Fact]
    public async Task UnknownParticipant_suspended_isNotFound()
    {
        using var browser = Browser(Api);

        using var response = await SendAsync(
            browser, HttpMethod.Post, $"/admin/participants/{Guid.NewGuid()}/suspend", await AdminTokenAsync(browser));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe("participant_not_found");
    }

    [Fact]
    public async Task Directory_searched_returnsWhatOtherModulesNeed()
    {
        await using var host = Host();

        (await FindAsync(host, Operator)).ShouldBe(new ParticipantInfo(Operator, "Operator <script>", ParticipantType.Operator, IsActive: true));
        (await FindAsync(host, ParticipantId.New())).ShouldBeNull();
    }

    private static async Task<ParticipantInfo?> FindAsync(WebApplicationFactory<Program> host, ParticipantId id)
    {
        await using var scope = host.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<IParticipantDirectory>().FindAsync(id, CancellationToken);
    }

    private static Task<string> AdminTokenAsync(HttpClient browser) => SignInAsync(browser, TestIdentity.AdminName, TestIdentity.AdminPassword);

    private static Task<string> StaffTokenAsync(HttpClient browser, string user) => SignInAsync(browser, user, StaffPassword);

    private static async Task<string> SignInAsync(HttpClient browser, string user, string password) =>
        (await new BackOfficeSession(browser).SignInAsync(user, password)).GetProperty("access_token").GetString()!;
}
