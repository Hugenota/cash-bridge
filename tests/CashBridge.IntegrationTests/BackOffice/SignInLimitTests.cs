using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>Anybody can come back from the login with a made-up code. It must not keep the employees out.</summary>
public sealed class SignInLimitTests(PostgresFixture postgres) : BackOfficeTest(postgres)
{
    private const string TokenEndpoint = "/connect/token";
    private const string Screen = Home + "transactions";
    private const string Stranger = "198.51.100.7";

    [Fact]
    public async Task ForgedReturns_ofOneStranger_reachTheApiOnlyInALimitedNumber()
    {
        for (var i = 0; i < 40; i++)
        {
            (await ReturnWithForgedCodeAsync(Stranger)).ShouldBe("/Error");
        }

        Gate.CountOf(TokenEndpoint).ShouldBe(30);
    }

    [Fact]
    public async Task ForgedReturns_ofManyStrangers_doNotStopTheEmployees()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        for (var i = 0; i < 80; i++)
        {
            (await ReturnWithForgedCodeAsync($"203.0.113.{i % 4}")).ShouldBe("/Error");
        }

        // The token of the employee who is already here ends, and another employee comes.
        Api.Clock.Advance(TimeSpan.FromMinutes(10));
        var (api, _) = OpenScreen();
        await api.CheckSessionAsync(CancellationToken);
        using var second = NewBrowser("192.0.2.1");
        (await second.SignInAsync(Screen, "adam", StaffPassword)).Address.ShouldBe(new Uri(Screen));
    }

    [Fact]
    public async Task AddressesOfOneIPv6Network_countAsOneStranger()
    {
        for (var i = 1; i <= 35; i++)
        {
            await ReturnWithForgedCodeAsync($"2001:db8:1:2::{i:x}");
        }

        Gate.CountOf(TokenEndpoint).ShouldBe(30);
        await ReturnWithForgedCodeAsync("2001:db8:1:3::1");
        Gate.CountOf(TokenEndpoint).ShouldBe(31);
    }

    [Fact]
    public async Task ManyEmployees_comingTogether_allSignIn()
    {
        for (var i = 1; i <= 34; i++)
        {
            using var employee = NewBrowser($"192.0.2.{i}");

            (await employee.SignInAsync(Screen, "olga", StaffPassword)).Address.ShouldBe(new Uri(Screen));
        }
    }

    /// <summary>The stranger has a real "state", because the BackOffice gives one to everybody.</summary>
    private async Task<string> ReturnWithForgedCodeAsync(string address)
    {
        using var stranger = NewBrowser(address);
        using var challenge = await stranger.SendAsync(HttpMethod.Get, new Uri(Home));
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        using var response = await stranger.SendAsync(
            HttpMethod.Get, new Uri($"{Home}signin-oidc?code=forged&state={Uri.EscapeDataString(state)}"));

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);

        return response.Headers.Location!.ToString();
    }
}
