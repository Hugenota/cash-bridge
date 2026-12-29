using System.Net;
using CashBridge.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>The sessions of a device as the device uses them.</summary>
public sealed class DeviceApiTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    private const string Sessions = "/v1/device/sessions";

    [Fact]
    public async Task Session_ofOneCustomer_goesFromTheCodeToTheConsent()
    {
        var (_, token) = await DeviceAsync();

        var opened = await OpenAsync(token);

        opened.Status.ShouldBe(HttpStatusCode.OK);
        opened.Body.GetProperty("qrContent").GetString()!.ShouldStartWith(ApiFactory.QrPrefix);
        opened.Body.GetProperty("expiresAt").GetDateTimeOffset().ShouldBe(Api.Clock.GetUtcNow().AddSeconds(120));
        var session = SessionOf(opened);
        (await ReadAsync(session, token)).ShouldBe("WaitingForScan");

        var claimed = await ClaimAsync(TokenOf(opened));
        (await ReadAsync(session, token)).ShouldBe("WaitingForConsent");

        (await StepAsync(IdOf(claimed.Body), "authorize")).Status.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(session, token)).ShouldBe("Authorized");
    }

    [Fact]
    public async Task Open_repeatedWithTheSameKey_returnsTheSameCode()
    {
        var (_, token) = await DeviceAsync();
        var key = RequestKey();

        var first = await OpenAsync(token, key: key);
        var repeated = await OpenAsync(token, key: key);

        repeated.Body.GetRawText().ShouldBe(first.Body.GetRawText());
        (await ClaimAsync(TokenOf(first))).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(50_000, "EUR", "currency_not_supported")]
    [InlineData(0, "PLN", "invalid_amount")]
    [InlineData(-1, "PLN", "invalid_amount")]
    public async Task Open_withAmountTheDeviceCannotPay_isRefused(long minorUnits, string currency, string code)
    {
        var (_, token) = await DeviceAsync();

        await QueryAsync(context => context.Database.ExecuteSqlAsync($"UPDATE devices.devices SET currencies = array_remove(currencies, 'EUR')", CancellationToken));

        var refused = await OpenAsync(token, new { minorUnits, currency });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        CodeOf(refused).ShouldBe(code);
    }

    [Fact]
    public async Task Open_atADeviceThatCannotDispense_isRefused()
    {
        var (_, token) = await DeviceAsync();
        await QueryAsync(context => context.Database.ExecuteSqlAsync($"UPDATE devices.devices SET capabilities_can_dispense = false", CancellationToken));

        var refused = await OpenAsync(token);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        CodeOf(refused).ShouldBe("operation_not_supported");
    }

    [Fact]
    public async Task Open_whileACustomerDecides_isBusyOnlyUntilTheWithdrawalEnds()
    {
        var (_, token) = await DeviceAsync();
        var id = IdOf((await ClaimAsync(TokenOf(await OpenAsync(token)))).Body);
        var key = RequestKey();

        var busy = await OpenAsync(token, key: key);
        await StepAsync(id, "decline");
        var free = await OpenAsync(token, key: key);

        busy.Status.ShouldBe(HttpStatusCode.Conflict);
        CodeOf(busy).ShouldBe("device_busy");
        busy.RetryAfter.ShouldNotBeNull();
        free.Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_beforeTheConsent_endsEverything(bool claimed)
    {
        var (device, token) = await DeviceAsync();
        var opened = await OpenAsync(token);
        var id = claimed ? IdOf((await ClaimAsync(TokenOf(opened))).Body) : Guid.Empty;

        var cancelled = await CancelAsync(SessionOf(opened), token);
        var again = await CancelAsync(SessionOf(opened), token);

        cancelled.Status.ShouldBe(HttpStatusCode.OK);
        cancelled.Body.GetProperty("status").GetString().ShouldBe("Ended");
        again.Body.GetRawText().ShouldBe(cancelled.Body.GetRawText());
        if (claimed)
        {
            (await StatusAsync(id)).ShouldBe("Cancelled");
            (await QueryAsync(context => context.Set<CashBridge.Transactions.WithdrawalEvent>().SingleAsync(CancellationToken)))
                .Actor.ShouldBe($"device:{device}");
        }
        else
        {
            CodeOf(await ClaimAsync(TokenOf(opened))).ShouldBe("session_expired");
        }
    }

    [Fact]
    public async Task Cancel_afterTheConsent_isRefused()
    {
        var (_, token) = await DeviceAsync();
        var opened = await OpenAsync(token);
        var id = IdOf((await ClaimAsync(TokenOf(opened))).Body);
        await StepAsync(id, "authorize");

        var refused = await CancelAsync(SessionOf(opened), token);

        refused.Status.ShouldBe(HttpStatusCode.Conflict);
        CodeOf(refused).ShouldBe("invalid_transition");
        (await StatusAsync(id)).ShouldBe("Authorized");
    }

    [Fact]
    public async Task ForeignSession_usedByAnotherDevice_looksExactlyLikeAMissingOne()
    {
        var (_, token) = await DeviceAsync();
        var (_, stranger) = await DeviceAsync();
        var session = SessionOf(await OpenAsync(token));

        var foreignRead = await GetAsync(session, stranger);
        var foreignCancel = await CancelAsync(session, stranger);

        foreignRead.Status.ShouldBe(HttpStatusCode.NotFound);
        CodeOf(foreignRead).ShouldBe("session_not_found");
        WithoutTrace(foreignRead.Body).ShouldBe(WithoutTrace((await GetAsync(Guid.NewGuid(), stranger)).Body));
        foreignCancel.Status.ShouldBe(HttpStatusCode.NotFound);
        WithoutTrace(foreignCancel.Body).ShouldBe(WithoutTrace((await CancelAsync(Guid.NewGuid(), stranger)).Body));
        (await ReadAsync(session, token)).ShouldBe("WaitingForScan");
    }

    [Fact]
    public async Task SuspendedDevice_mayOnlyReadItsSession()
    {
        var (device, token) = await DeviceAsync();
        var session = SessionOf(await OpenAsync(token));
        await AdminDoesAsync(device, "suspend");

        (await OpenAsync(token)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await CancelAsync(session, token)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await ReadAsync(session, token)).ShouldBe("WaitingForScan");
    }

    [Fact]
    public async Task HundredsOfReads_atOnce_neverExhaustTheConnections()
    {
        var (_, token) = await DeviceAsync();
        var opened = await OpenAsync(token);
        await ClaimAsync(TokenOf(opened));

        var answers = await Task.WhenAll(Enumerable.Range(0, 300).Select(_ => GetAsync(SessionOf(opened), token)))
            .WaitAsync(TimeSpan.FromSeconds(60), CancellationToken);

        answers.ShouldAllBe(answer => answer.Status == HttpStatusCode.OK);
    }

    private static Guid SessionOf(ApiAnswer opened) => opened.Body.GetProperty("sessionId").GetGuid();

    private static string TokenOf(ApiAnswer opened) => opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..];

    private async Task<(Guid Id, string Token)> DeviceAsync()
    {
        using var key = NewKey();
        var device = await RegisteredDeviceAsync(key);

        return (device, await DeviceTokenAsync(device, key));
    }

    private Task<ApiAnswer> OpenAsync(string token, object? amount = null, string? key = null) =>
        SendJsonAsync(HttpMethod.Post, Sessions, new { operationType = "Withdrawal", amount = amount ?? Amount }, token, key ?? RequestKey());

    private Task<ApiAnswer> GetAsync(Guid session, string token) => SendJsonAsync(HttpMethod.Get, $"{Sessions}/{session}", null, token, null);

    private Task<ApiAnswer> CancelAsync(Guid session, string token) =>
        SendJsonAsync(HttpMethod.Post, $"{Sessions}/{session}/cancel", null, token, RequestKey());

    private async Task<string?> ReadAsync(Guid session, string token) =>
        (await GetAsync(session, token)).Body.GetProperty("status").GetString();
}
