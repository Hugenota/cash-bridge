using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Sessions;

public sealed class SessionTests(PostgresFixture postgres) : ApiTest(postgres)
{
    private const string ClaimKey = "7d1f0a52-0c55-4a53-9d1c-000000000001";

    private static readonly DeviceId Device = DeviceId.New();
    private static readonly ParticipantId Bank = ParticipantId.New();
    private static readonly Money Amount = new(50_000, Currency.PLN);

    [Fact]
    public async Task OpenSession_claimed_returnsWhatTheDeviceAskedFor()
    {
        var opened = await OpenAsync();

        opened.ExpiresAt.ShouldBe(Api.Clock.GetUtcNow().AddSeconds(120));
        opened.QrContent.ShouldStartWith(ApiFactory.QrPrefix);
        var claimed = (await ClaimAsync(TokenOf(opened))).Value;

        claimed.TransactionId.Value.ShouldNotBe(Guid.Empty);
        claimed.ShouldBe(new SessionClaimed(
            opened.SessionId, claimed.TransactionId, Device, Bank, OperationType.Withdrawal, Amount, Api.Clock.GetUtcNow()));
    }

    [Fact]
    public async Task FiftyParallelClaims_ofOneSession_exactlyOneSucceeds()
    {
        var token = TokenOf(await OpenAsync());

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => ClaimAsync(token, claimKey: $"{ClaimKey}-{i}")));

        results.Count(result => result.IsSuccess).ShouldBe(1);
        results.Where(result => !result.IsSuccess).ShouldAllBe(result => result.Error.Code == "session_already_claimed");
        (await QueryAsync(context => context.Set<CashBridge.SharedKernel.Persistence.OutboxMessage>().CountAsync(CancellationToken))).ShouldBe(1);
    }

    [Theory]
    [InlineData(119, null)]
    [InlineData(120, "session_expired")]
    [InlineData(121, "session_expired")]
    public async Task Claim_aroundTheDeadline_worksOnlyBeforeIt(int seconds, string? refusal)
    {
        var token = TokenOf(await OpenAsync());
        Api.Clock.Advance(TimeSpan.FromSeconds(seconds));

        var result = await ClaimAsync(token);

        CodeOf(result).ShouldBe(refusal);
    }

    [Fact]
    public async Task SecondSession_openedOnTheSameDevice_disablesTheFirstCode()
    {
        var first = TokenOf(await OpenAsync());
        var otherDevice = TokenOf(await OpenAsync(DeviceId.New()));
        var second = TokenOf(await OpenAsync());

        CodeOf(await ClaimAsync(first)).ShouldBe("session_expired");
        CodeOf(await ClaimAsync(second)).ShouldBeNull();
        CodeOf(await ClaimAsync(otherDevice)).ShouldBeNull();
    }

    [Fact]
    public async Task ParallelSessions_onOneDevice_leaveOneOpen()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => OpenAsync()));

        (await QueryAsync(context => context.Sessions.CountAsync(s => s.Status == SessionStatus.Open, CancellationToken))).ShouldBe(1);
        (await QueryAsync(context => context.Sessions.CountAsync(CancellationToken))).ShouldBe(20);
    }

    [Fact]
    public async Task SameClaim_repeatedEvenAfterTheDeadline_returnsTheFirstResult()
    {
        var token = TokenOf(await OpenAsync());
        var first = await ClaimAsync(token);
        Api.Clock.Advance(TimeSpan.FromMinutes(10));

        (await ClaimAsync(token)).Value.ShouldBe(first.Value);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task ClaimedSession_claimedByAnyoneElse_isRefused(bool otherBank, bool otherCustomer, bool otherKey)
    {
        var token = TokenOf(await OpenAsync());
        await ClaimAsync(token);

        var second = await ClaimAsync(
            token,
            otherBank ? ParticipantId.New() : Bank,
            otherCustomer ? "customer-2" : "customer-1",
            otherKey ? $"{ClaimKey}-2" : ClaimKey);

        CodeOf(second).ShouldBe("session_already_claimed");
    }

    [Fact]
    public async Task UnknownTokens_aboveTheLimit_areLimitedWithoutBlockingRealOnes()
    {
        var token = TokenOf(await OpenAsync());

        var codes = (await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => ClaimAsync("guess")))).Select(CodeOf).ToList();

        codes.Count(code => code == "session_not_found").ShouldBe(20);
        codes.Count(code => code == "too_many_failed_claims").ShouldBe(10);
        CodeOf(await ClaimAsync("guess")).ShouldBe("too_many_failed_claims");
        CodeOf(await ClaimAsync(token)).ShouldBeNull();
        CodeOf(await ClaimAsync("guess", ParticipantId.New())).ShouldBe("session_not_found");

        Api.Clock.Advance(TimeSpan.FromMinutes(1));

        CodeOf(await ClaimAsync("guess")).ShouldBe("session_not_found");
    }

    [Fact]
    public async Task LateScans_ofRealCodes_doNotCountAsGuessing()
    {
        var expired = TokenOf(await OpenAsync());
        var current = TokenOf(await OpenAsync());
        for (var i = 0; i < 25; i++)
        {
            CodeOf(await ClaimAsync(expired)).ShouldBe("session_expired");
        }

        CodeOf(await ClaimAsync(current)).ShouldBeNull();
    }

    [Theory]
    [InlineData(long.MinValue, false)]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1_000_000, true)]
    [InlineData(1_000_001, false)]
    [InlineData(long.MaxValue, false)]
    public async Task Amount_atTheLimits_isChecked(long minorUnits, bool accepted)
    {
        await using var scope = Api.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ISessions>()
            .OpenAsync(Device, OperationType.Withdrawal, new Money(minorUnits, Currency.EUR), CancellationToken);

        result.IsSuccess.ShouldBe(accepted);
        if (!accepted)
        {
            result.Error.Code.ShouldBe("invalid_amount");
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public async Task CustomerRef_atTheLimits_isChecked(int length, bool accepted)
    {
        var token = TokenOf(await OpenAsync());

        CodeOf(await ClaimAsync(token, customerRef: new string('x', length))).ShouldBe(accepted ? null : "invalid_customer_ref");
    }

    [Fact]
    public async Task CustomerRef_withControlCharacter_isRefused() =>
        CodeOf(await ClaimAsync(TokenOf(await OpenAsync()), customerRef: "a\nb")).ShouldBe("invalid_customer_ref");

    [Fact]
    public async Task Database_readByAnOutsider_containsNoTokenAndNoKey()
    {
        var token = TokenOf(await OpenAsync());
        await ClaimAsync(token);

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT string_agg(s::text, ' ') FROM sessions.qr_sessions s),
                   (SELECT string_agg(o::text, ' ') FROM sessions.outbox_messages o)
            """;
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        await reader.ReadAsync(CancellationToken);
        var (sessions, outbox) = (reader.GetString(0), reader.GetString(1));

        sessions.ShouldNotContain(token);
        sessions.ShouldNotContain(ClaimKey);
        sessions.ShouldContain("customer-1");
        outbox.ShouldContain("sessions.claimed");
        outbox.ShouldNotContain(token);
        outbox.ShouldNotContain("customer-1");
    }

    private static string TokenOf(OpenedSession session) => session.QrContent[ApiFactory.QrPrefix.Length..];

    private static string? CodeOf(Result result) => result.IsSuccess ? null : result.Error.Code;

    private async Task<OpenedSession> OpenAsync(DeviceId? device = null)
    {
        await using var scope = Api.Services.CreateAsyncScope();

        return (await scope.ServiceProvider.GetRequiredService<ISessions>()
            .OpenAsync(device ?? Device, OperationType.Withdrawal, Amount, CancellationToken)).Value;
    }

    private async Task<Result<SessionClaimed>> ClaimAsync(
        string token, ParticipantId? provider = null, string customerRef = "customer-1", string claimKey = ClaimKey)
    {
        await using var scope = Api.Services.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<ISessions>()
            .ClaimAsync(token, provider ?? Bank, customerRef, claimKey, CancellationToken);
    }

    private async Task<T> QueryAsync<T>(Func<SessionsDbContext, Task<T>> query)
    {
        await using var scope = Api.Services.CreateAsyncScope();

        return await query(scope.ServiceProvider.GetRequiredService<SessionsDbContext>());
    }
}
