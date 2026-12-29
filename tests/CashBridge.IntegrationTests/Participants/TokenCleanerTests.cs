using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Participants.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace CashBridge.IntegrationTests.Participants;

public sealed class TokenCleanerTests(PostgresFixture postgres) : IdentityTest(postgres)
{
    [Fact]
    public async Task OldTokens_cleaned_areDeletedAndValidOnesStay()
    {
        await TokenAsync(Client, TestIdentity.BankClientId, TestIdentity.BankSecret);
        Api.Clock.Advance(TimeSpan.FromDays(2));
        await TokenAsync(Client, TestIdentity.BankClientId, TestIdentity.BankSecret);

        await Api.Services.GetServices<IHostedService>().OfType<TokenCleaner>().Single().CleanAsync(CancellationToken);

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM participants.oauth_tokens", connection);
        (await command.ExecuteScalarAsync(CancellationToken)).ShouldBe(1L);
    }
}
