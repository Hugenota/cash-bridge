using System.Net;
using System.Net.Http.Headers;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Participants;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.Transactions;
using Microsoft.AspNetCore.Builder;

namespace CashBridge.IntegrationTests.SharedKernel;

/// <summary>Idempotency behind the real sign-in and the real order of the pipeline, see Program.cs.</summary>
public sealed class IdempotencyWithTokensTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    private const string Probe = "/probe/idempotent";
    private readonly string _key = Guid.CreateVersion7().ToString();

    [Fact]
    public async Task SameKey_ofTwoBanks_isTwoRequestsAndRepeatsPerBank()
    {
        var runs = 0;
        await using var host = Host(endpoints: app => app.MapPost(Probe, () => Interlocked.Increment(ref runs))
            .RequireAuthorization(AccessPolicies.Provider).RequireIdempotency<TransactionsDbContext>());
        using var client = host.CreateClient();
        var bank = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        var other = await TokenAsync(client, "other-provider", OtherSecret);

        (await PostAsync(client, bank)).ShouldBe((HttpStatusCode.OK, "1"));
        (await PostAsync(client, other)).ShouldBe((HttpStatusCode.OK, "2"));

        // A new token is still the same client.
        var newToken = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        (await PostAsync(client, newToken)).ShouldBe((HttpStatusCode.OK, "1"));
        runs.ShouldBe(2);
    }

    [Fact]
    public async Task RequestWithoutRight_withKnownKey_getsNoStoredAnswerAndStoresNothing()
    {
        await using var host = Host(endpoints: app => app.MapPost(Probe, () => "secret")
            .RequireAuthorization(AccessPolicies.Provider).RequireIdempotency<TransactionsDbContext>());
        using var client = host.CreateClient();
        var anOperator = await TokenAsync(client, "operator", OperatorSecret);

        (await PostAsync(client, token: null)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        (await PostAsync(client, anOperator)).Status.ShouldBe(HttpStatusCode.Forbidden);
        var bank = await TokenAsync(client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        (await PostAsync(client, bank)).ShouldBe((HttpStatusCode.OK, "secret"));
        var refused = await PostAsync(client, token: null);

        refused.Status.ShouldBe(HttpStatusCode.Unauthorized);
        refused.Body.ShouldNotContain("secret");
    }

    private async Task<(HttpStatusCode Status, string Body)> PostAsync(HttpClient client, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Probe);
        request.Headers.Add("Idempotency-Key", _key);
        request.Headers.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, CancellationToken);

        return (response.StatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
    }
}
