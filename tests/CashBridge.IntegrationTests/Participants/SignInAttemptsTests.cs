using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Participants.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

/// <summary>Guessing a password has to be hopeless, and must not keep the owner of the account out.</summary>
public sealed class SignInAttemptsTests(PostgresFixture postgres) : IdentityTest(postgres), IAsyncLifetime
{
    private const string Owner = "192.0.2.1";
    private const string Attacker = "198.51.100.7";

    private WebApplicationFactory<Program> _host = null!;

    public new async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _host = Host(services: services => services.AddSingleton<IStartupFilter, AddressFromHeader>());
    }

    public new async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await base.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("olga")]
    [InlineData("OLGA")]
    public async Task FiveWrongPasswords_sentTogether_blockTheAddressForFifteenMinutes(string name)
    {
        // Each attempt has its own cookies. In a shared jar they replace each other's form token, and a refused form is not an attempt.
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ShouldFailAsync(Attacker, name)));

        await ShouldFailAsync(Attacker, "olga", StaffPassword);
        await ShouldSignInAsync(Attacker, "adam");
        Api.Clock.Advance(TimeSpan.FromMinutes(14));
        await ShouldFailAsync(Attacker, "olga", StaffPassword);
        Api.Clock.Advance(TimeSpan.FromMinutes(1));
        await ShouldSignInAsync(Attacker, "olga");
    }

    /// <summary>INT-01, note A2: the name of the administrator is known to everybody.</summary>
    [Fact]
    public async Task WrongPasswordsFromAnotherAddress_repeatedAllTheTime_doNotStopTheOwner()
    {
        for (var round = 0; round < 4; round++)
        {
            for (var attempt = 0; attempt < 6; attempt++)
            {
                await ShouldFailAsync(Attacker, "olga");
            }

            await ShouldSignInAsync(Owner, "olga");
            Api.Clock.Advance(TimeSpan.FromMinutes(15));
        }
    }

    [Fact]
    public async Task FourWrongPasswords_thenTheRightOne_startTheCountAgain()
    {
        for (var round = 0; round < 2; round++)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await ShouldFailAsync(Owner, "olga");
            }

            await ShouldSignInAsync(Owner, "olga");
        }
    }

    [Fact]
    public async Task WrongPasswordsFromManyAddresses_blockOnlyAddressesWithoutEarlierSignIn()
    {
        await ShouldSignInAsync(Owner, "olga");
        for (var i = 1; i <= 20; i++)
        {
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ShouldFailAsync($"203.0.113.{i}", "olga")));
        }

        await ShouldFailAsync("203.0.113.100", "olga", StaffPassword);
        await ShouldSignInAsync("203.0.113.100", "adam");
        await ShouldSignInAsync(Owner, "olga");

        Api.Clock.Advance(TimeSpan.FromMinutes(15));
        await ShouldSignInAsync("203.0.113.100", "olga");
    }

    /// <summary>One customer of a hosting company has more addresses in such a network than anybody could count.</summary>
    [Fact]
    public async Task AddressesOfOneIPv6Network_countAsOne()
    {
        for (var i = 1; i <= 5; i++)
        {
            await ShouldFailAsync($"2001:db8:1:2::{i}", "olga");
        }

        await ShouldFailAsync("2001:db8:1:2:ffff::1", "olga", StaffPassword);
        await ShouldSignInAsync("2001:db8:1:3::1", "olga");
    }

    [Fact]
    public async Task IPv4AddressInIPv6Form_isTheSameAddress()
    {
        for (var i = 0; i < 5; i++)
        {
            await ShouldFailAsync(Attacker, "olga");
        }

        await ShouldFailAsync($"::ffff:{Attacker}", "olga", StaffPassword);
    }

    /// <summary>
    /// Attempts with one name wait for each other, and each of them holds a connection to the database. Too many at once would
    /// take all connections, and nothing else would work any more, withdrawals included.
    /// </summary>
    [Fact]
    public async Task ManyAttemptsAtOnce_waitOnlyInALimitedNumber()
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection)
        {
            Parameters = { new() { Value = BitConverter.ToInt64(SignInAttempts.HashOf("OLGA")) } },
        };
        await hold.ExecuteNonQueryAsync(CancellationToken);

        var attempts = Enumerable.Range(1, 40).Select(i => LogInAsync($"2001:db8:{i:x}::1", "olga", StaffPassword)).ToList();
        for (var i = 0; i < 30; i++)
        {
            var refused = await Task.WhenAny(attempts).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
            attempts.Remove(refused);
            using var answer = await refused;
            answer.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(5));
            (await answer.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("Too many people are signing in");
        }

        attempts.ShouldAllBe(attempt => !attempt.IsCompleted);
        await transaction.CommitAsync(CancellationToken);

        foreach (var attempt in attempts)
        {
            using var answer = await attempt;
            answer.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        // Nobody was counted as wrong, and the places are free again.
        (await CountAsync("SELECT coalesce(sum(failures), 0)::bigint FROM participants.sign_in_attempts")).ShouldBe(0);
        await ShouldSignInAsync(Owner, "olga");
    }

    /// <summary>The limit of requests has to count the same way, or one subscriber could send any number of them.</summary>
    [Fact]
    public async Task RequestsFromOneIPv6Network_areLimitedTogether()
    {
        for (var i = 1; i <= 30; i++)
        {
            (await RequestTokenAsync($"2001:db8:1:2::{i:x}")).ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await RequestTokenAsync("2001:db8:1:2:ffff::1")).ShouldBe(HttpStatusCode.TooManyRequests);
        (await RequestTokenAsync("2001:db8:1:3::1")).ShouldBe(HttpStatusCode.Unauthorized);
        (await RequestTokenAsync(Owner)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>People sometimes type the password into the wrong field.</summary>
    [Fact]
    public async Task TypedName_isNotStoredAsText()
    {
        await ShouldFailAsync(Owner, "my secret password");

        (await CountAsync("SELECT count(*) FROM participants.sign_in_attempts WHERE sign_in_attempts::text ILIKE '%secret%'")).ShouldBe(0);
        (await CountAsync("SELECT count(*) FROM participants.sign_in_attempts")).ShouldBe(1);
    }

    [Fact]
    public async Task OldAttempts_cleaned_areDeletedAndKnownAddressesStay()
    {
        await ShouldFailAsync(Attacker, "olga");
        await ShouldSignInAsync(Owner, "olga");
        var cleaner = _host.Services.GetServices<IHostedService>().OfType<TokenCleaner>().Single();

        Api.Clock.Advance(TimeSpan.FromDays(2));
        await cleaner.CleanAsync(CancellationToken);
        (await CountAsync("SELECT count(*) FROM participants.sign_in_attempts")).ShouldBe(1);

        Api.Clock.Advance(TimeSpan.FromDays(29));
        await cleaner.CleanAsync(CancellationToken);
        (await CountAsync("SELECT count(*) FROM participants.sign_in_attempts")).ShouldBe(0);
    }

    private async Task ShouldFailAsync(string address, string user, string password = "wrong")
    {
        using var response = await LogInAsync(address, user, password);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(CancellationToken)).ShouldContain("The user name or the password is not correct");
    }

    private async Task ShouldSignInAsync(string address, string user)
    {
        using var response = await LogInAsync(address, user, StaffPassword);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    private async Task<HttpResponseMessage> LogInAsync(string address, string user, string password)
    {
        using var browser = Browser(_host);
        browser.DefaultRequestHeaders.Add(AddressFromHeader.Name, address);

        return await new BackOfficeSession(browser).LogInAsync(user, password);
    }

    private async Task<HttpStatusCode> RequestTokenAsync(string address)
    {
        using var client = Browser(_host);
        client.DefaultRequestHeaders.Add(AddressFromHeader.Name, address);
        using var response = await RequestTokenAsync(client, TestIdentity.BankClientId, "wrong");

        return response.StatusCode;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
#pragma warning disable CA2100 // Every text is a constant of this class.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100

        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    /// <summary>The test server has no network, so the test says where a request comes from.</summary>
    private sealed class AddressFromHeader : IStartupFilter
    {
        public const string Name = "X-Test-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[Name].ToString());

                return following(context);
            });
            next(app);
        };
    }
}
