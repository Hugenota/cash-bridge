extern alias BackOffice;

using System.Net;
using BackOffice::CashBridge.BackOffice.Identity;
using BackOffice::CashBridge.BackOffice.Platform;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>What happens to a session while its screens stay open.</summary>
public sealed class StaffSessionTests(PostgresFixture postgres) : BackOfficeTest(postgres)
{
    private const string TokenPath = "/connect/token";
    private static readonly TimeSpan AlmostExpired = TimeSpan.FromMinutes(9.7);

    [Fact]
    public async Task Token_aboutToExpire_isReplacedOnceForAllTabs()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var before = Session.Tokens.Access;
        Api.Clock.Advance(AlmostExpired);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => OpenScreen().Api.CheckSessionAsync(CancellationToken)));

        Gate.CountOf(TokenPath).ShouldBe(2);
        Session.Tokens.Access.ShouldNotBe(before);
        Gate.Requests.Where(request => request.Token is not null).ShouldAllBe(request => request.Token == Session.Tokens.Access);
    }

    [Fact]
    public async Task Token_refusedBeforeItsTime_isReplacedAndTheRequestRepeated()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        var old = Session.Tokens.Access;
        Gate.Instead = request => Task.FromResult(
            request.Headers.Authorization?.Parameter == old ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : null);

        await screen.Api.CheckSessionAsync(CancellationToken);

        screen.Watch.State.ShouldBe(SessionState.Active);
        Gate.CountOf(TokenPath).ShouldBe(2);
    }

    // The API forgets the old refresh token, so losing the answer would end the session.
    [Fact]
    public async Task Tab_closedDuringTheRefresh_doesNotLoseTheNewToken()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        Api.Clock.Advance(AlmostExpired);
        using var tab = new CancellationTokenSource();
        Gate.Instead = async request =>
        {
            if (request.RequestUri!.AbsolutePath == TokenPath)
            {
                await tab.CancelAsync();
            }

            return null;
        };

        await Should.ThrowAsync<OperationCanceledException>(() => OpenScreen().Api.CheckSessionAsync(tab.Token));
        Gate.Instead = null;

        await OpenScreen().Api.CheckSessionAsync(CancellationToken);
        Gate.CountOf(TokenPath).ShouldBe(2);
    }

    [Fact]
    public async Task Session_endedByTheApi_asksForTheLogin()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        var session = Session;
        Api.Clock.Advance(AlmostExpired);
        Gate.Instead = request => Task.FromResult(
            request.RequestUri!.AbsolutePath == TokenPath ? new HttpResponseMessage(HttpStatusCode.BadRequest) : null);

        await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));

        screen.Watch.State.ShouldBe(SessionState.Ended);
        Staff.Services.GetRequiredService<StaffSessions>().Find(session.Ticket.Principal).ShouldBeNull();
        using var page = await Employee.SendAsync(HttpMethod.Get, new Uri(Home + "transactions"));
        page.StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Employee_signedOutInAnotherTab_seesNothingMoreInThisOne()
    {
        var page = await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        await Employee.SubmitAsync(page);
        Gate.Requests.Clear();

        await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));

        screen.Watch.State.ShouldBe(SessionState.Ended);
        Gate.Requests.ShouldBeEmpty();
    }

    // The first tab still shows the first person, so nothing in it may be done in the name of the second one.
    [Fact]
    public async Task AnotherPerson_signedInFromASecondTab_endsTheFirstTab()
    {
        var firstTab = await Employee.OpenAsync(Home);
        var secondTab = await Employee.OpenAsync(Home);
        await Employee.SubmitAsync(firstTab, ("user", "olga"), ("password", StaffPassword));
        var screen = OpenScreen();
        await Employee.SubmitAsync(secondTab, ("user", TestIdentity.AdminName), ("password", TestIdentity.AdminPassword));
        Gate.Requests.Clear();

        await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));

        screen.Watch.State.ShouldBe(SessionState.Ended);
        Gate.Requests.ShouldBeEmpty();
        // The second person is not affected.
        var second = OpenScreen();
        await second.Api.CheckSessionAsync(CancellationToken);
        second.Watch.State.ShouldBe(SessionState.Active);
    }

    [Fact]
    public async Task SamePerson_signedInFromASecondTab_keepsBothTabs()
    {
        var firstTab = await Employee.OpenAsync(Home);
        var secondTab = await Employee.OpenAsync(Home);
        await Employee.SubmitAsync(firstTab, ("user", "olga"), ("password", StaffPassword));
        var screen = OpenScreen();
        await Employee.SubmitAsync(secondTab, ("user", "olga"), ("password", StaffPassword));

        await screen.Api.CheckSessionAsync(CancellationToken);

        screen.Watch.State.ShouldBe(SessionState.Active);
    }

    // A request of the first tab may still be on its way when the second person signs in.
    [Fact]
    public async Task OldSession_ended_doesNotEndTheNewOne()
    {
        var firstTab = await Employee.OpenAsync(Home);
        var secondTab = await Employee.OpenAsync(Home);
        await Employee.SubmitAsync(firstTab, ("user", "olga"), ("password", StaffPassword));
        var old = Session;
        await Employee.SubmitAsync(secondTab, ("user", TestIdentity.AdminName), ("password", TestIdentity.AdminPassword));

        Staff.Services.GetRequiredService<StaffSessions>().End(old);

        Session.ShouldNotBe(old);
    }

    [Fact]
    public async Task Session_afterEightHours_endsAlsoWithoutTheApi()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        Api.Clock.Advance(TimeSpan.FromHours(8));

        await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));

        screen.Watch.State.ShouldBe(SessionState.Ended);
    }

    [Theory]
    [InlineData(TokenPath)]
    [InlineData("/admin/me")]
    public async Task Api_notResponding_doesNotEndTheSession(string path)
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        Api.Clock.Advance(AlmostExpired);
        foreach (var failure in new Func<HttpResponseMessage>[]
        {
            () => new(HttpStatusCode.InternalServerError),
            () => new(HttpStatusCode.TooManyRequests),
            () => new(HttpStatusCode.OK) { Content = new StringContent("<html>") },
            () => throw new HttpRequestException("No connection."),
            () => throw new TaskCanceledException("Too slow."),
        })
        {
            Gate.Instead = request => Task.FromResult(request.RequestUri!.AbsolutePath == path ? failure() : null);
            await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));
        }

        Gate.Instead = null;
        await screen.Api.CheckSessionAsync(CancellationToken);
        screen.Watch.State.ShouldBe(SessionState.Active);
    }

    [Fact]
    public async Task Role_takenAway_isNoticedAfterTheNextRefresh()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        await using (var scope = ApiHost.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser<Guid>>>();
            (await users.RemoveFromRoleAsync((await users.FindByNameAsync("olga"))!, "Operations")).Succeeded.ShouldBeTrue();
        }

        Api.Clock.Advance(AlmostExpired);

        await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));

        screen.Watch.State.ShouldBe(SessionState.Refused);
    }

    // Otherwise the login, which needs no password again, and the refusal would follow each other forever.
    [Fact]
    public async Task NewSession_refusedAtOnce_isNotStartedAgain()
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var screen = OpenScreen();
        Gate.Instead = request => Task.FromResult(
            request.RequestUri!.AbsolutePath == TokenPath ? null : new HttpResponseMessage(HttpStatusCode.Unauthorized));

        await Should.ThrowAsync<AdminApiException>(() => screen.Api.CheckSessionAsync(CancellationToken));

        screen.Watch.State.ShouldBe(SessionState.Refused);
    }
}
