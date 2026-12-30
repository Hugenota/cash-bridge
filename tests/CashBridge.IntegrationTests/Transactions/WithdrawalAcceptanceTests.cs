using System.Net;
using System.Text;
using System.Text.Json;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CashBridge.IntegrationTests.Transactions;

/// <summary>
/// The withdrawal as the plan describes it, seen only from the outside: a bank and a device that use HTTP. The names in
/// the comments are the numbers of the acceptance cases.
/// </summary>
public sealed class WithdrawalAcceptanceTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    /// <summary>Every detail for the provider that looks for secrets, and the usual level for all the others.</summary>
    protected override Dictionary<string, string?> Settings() => new(base.Settings())
    {
        [$"Logging:{typeof(CapturedTelemetry).FullName}:LogLevel:Default"] = "Trace",
        // Below this level the library writes whole tokens, so the settings of the application never allow it.
        [$"Logging:{typeof(CapturedTelemetry).FullName}:LogLevel:OpenIddict"] = "Warning",
    };

    // W-02
    [Fact]
    public async Task WithdrawalInEuro_finished_usesOneCurrencyEverywhere()
    {
        var amount = new { minorUnits = 20_000, currency = "EUR" };
        var session = await OpenAsync(amount);
        var claimed = await ClaimAsync(session.Code);
        claimed.Body.GetProperty("amount").GetRawText().ShouldBe("""{"minorUnits":20000,"currency":"EUR"}""");
        var id = IdOf(claimed.Body);
        (await StepAsync(id, "authorize", new { holdReference = "hold-eur", amount })).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();

        var command = await OnlyCommandAsync();
        command.Amount.ShouldBe(new Money(20_000, Currency.EUR));
        (await ClaimAsync(command.CommandId)).EnsureSuccessStatusCode();
        var entry = Entry(command, 20_000);
        entry["dispensed"]!["currency"] = "EUR";
        (await ReportAsync(command.CommandId, entry)).EnsureSuccessStatusCode();
        await SettleAsync();

        var end = await StepAsync(id, "");
        end.Body.GetProperty("status").GetString().ShouldBe("Completed");
        end.Body.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("EUR");
        BankServer.Movements.ShouldBe(["capture hold-eur 20000 EUR"]);
    }

    // D-01, D-02, D-13
    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    [InlineData("nothing")]
    public async Task WithdrawalWithoutConsent_ended_neverReachesTheDeviceOrTheFunds(string step)
    {
        var id = await StartedAsync();
        if (step != "nothing")
        {
            (await StepAsync(id, step)).Status.ShouldBe(HttpStatusCode.OK);
        }

        await SettleAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(130));
        await SettleAsync();

        (await PendingAsync()).ShouldBeEmpty();
        BankServer.Requests.ShouldBeEmpty();
        (await StepAsync(id, "authorize")).Status.ShouldBe(HttpStatusCode.Conflict);
    }

    // D-09
    [Theory]
    [InlineData(119, HttpStatusCode.OK)]
    [InlineData(120, HttpStatusCode.Conflict)]
    public async Task ConsentAtTheLimitOfTime_given_countsOnlyBeforeIt(int seconds, HttpStatusCode expected)
    {
        var id = await StartedAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(seconds));

        (await StepAsync(id, "authorize")).Status.ShouldBe(expected);
    }

    // D-10, the most important rule of the platform: silence is never a proof that no cash was paid out.
    [Fact]
    public async Task DeviceSilentAfterItTookTheCommand_forDays_neverReleasesTheFunds()
    {
        var id = await AuthorizedAsync();
        var command = await OnlyCommandAsync();
        (await ClaimAsync(command.CommandId)).EnsureSuccessStatusCode();

        for (var day = 0; day < 3; day++)
        {
            Api.Clock.Advance(TimeSpan.FromDays(1));
            await SettleAsync();
        }

        BankServer.Requests.ShouldBeEmpty();
        var bank = await TokenAsync(Caller, TestIdentity.BankClientId, TestIdentity.BankSecret);
        (await StepAsync(id, "", token: bank)).Body.GetProperty("status").GetString().ShouldNotBeOneOf("Reversing", "Reversed");

        // The late truth still counts.
        using var late = await ReportAsync(command.CommandId, Entry(command), token: await DeviceTokenAsync(Device, Key));
        late.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SettleAsync();
        (await StepAsync(id, "", token: bank)).Body.GetProperty("status").GetString().ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    // C-02, C-06
    [Fact]
    public async Task CommandAndItsResult_sentManyTimesAtOnce_payAndCaptureOnce()
    {
        var id = await AuthorizedAsync();
        var command = await OnlyCommandAsync();

        var claims = await Task.WhenAll(Enumerable.Range(0, 20).Select(attempt => ClaimAsync(command.CommandId, key: $"attempt-{attempt}")));
        claims.Count(claim => claim.StatusCode == HttpStatusCode.OK).ShouldBe(1);
        claims.Count(claim => claim.StatusCode == HttpStatusCode.Conflict).ShouldBe(19);

        var reports = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReportAsync(command)));
        reports.ShouldAllBe(report => report.StatusCode == HttpStatusCode.NoContent);
        await SettleAsync();

        (await StatusAsync(id)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    // A-14: a suspended device starts nothing new, but the truth about the cash is always welcome.
    [Fact]
    public async Task DeviceSuspendedWhilePayingOut_reports_andTheWithdrawalEnds()
    {
        var id = await AuthorizedAsync();
        var command = await OnlyCommandAsync();
        (await ClaimAsync(command.CommandId)).EnsureSuccessStatusCode();
        await AdminDoesAsync(Device, "suspend");

        (await SendJsonAsync(HttpMethod.Post, "/v1/device/sessions", Session(Amount), Token, RequestKey())).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await ReportAsync(command, 30_000)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await SettleAsync();

        (await StatusAsync(id)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 30000 PLN"]);
    }

    // A-14
    [Fact]
    public async Task DeviceSuspendedBeforeItTookTheCommand_claims_andGetsNothing()
    {
        await AuthorizedAsync();
        var command = await OnlyCommandAsync();
        await AdminDoesAsync(Device, "suspend");

        (await ClaimAsync(command.CommandId)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        BankServer.Movements.ShouldBeEmpty();
    }

    // A-15: who did it, and when by the clock of the server. The device says in its result that it was another time.
    [Fact]
    public async Task HistoryOfAWithdrawal_read_namesWhoDidEveryStepAndWhen()
    {
        var start = Api.Clock.GetUtcNow();
        await AuthorizedAsync();
        var command = await OnlyCommandAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(10));
        (await ClaimAsync(command.CommandId)).EnsureSuccessStatusCode();
        await SettleAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(10));
        (await ReportAsync(command)).EnsureSuccessStatusCode();
        await SettleAsync();

        var history = await QueryAsync(context => context.Database.SqlQuery<string>(
            $"""
            SELECT name || ' ' || actor || ' ' || round(extract(epoch FROM occurred_at - {start})) AS "Value"
            FROM transactions.transaction_events ORDER BY sequence
            """).ToListAsync(CancellationToken));

        history.ShouldBe(
        [
            $"authorized client:{TestIdentity.BankClientId} 0",
            $"dispensing_started device:{Device} 10",
            $"dispensed device:{Device} 20",
            "provider_confirmed system 20",
        ]);
    }

    // I-05
    [Fact]
    public async Task SameKey_usedByTwoBanks_belongsToEachOfThem()
    {
        var other = await TokenAsync(Caller, "other-provider", OtherSecret);
        var key = RequestKey();
        var first = await ClaimWithKeyAsync(BankToken);
        first.Status.ShouldBe(HttpStatusCode.OK);
        (await StepAsync(IdOf(first.Body), "decline")).Status.ShouldBe(HttpStatusCode.OK);

        var second = await ClaimWithKeyAsync(other);

        second.Status.ShouldBe(HttpStatusCode.OK, second.Body.GetRawText());
        IdOf(second.Body).ShouldNotBe(IdOf(first.Body));
        (await StepAsync(IdOf(second.Body), "")).Status.ShouldBe(HttpStatusCode.NotFound);

        async Task<ApiAnswer> ClaimWithKeyAsync(string token) => await SendJsonAsync(
            HttpMethod.Post, "/v1/partner/sessions/claim", new { token = (await OpenAsync(Amount)).Code, customerRef = "customer-1" }, token, key);
    }

    // D-14
    [Fact]
    public async Task SecondCode_shownByTheDevice_disablesTheFirst()
    {
        var first = await OpenAsync(Amount);
        var second = await OpenAsync(Amount);

        (await ClaimAsync(first.Code)).Status.ShouldNotBe(HttpStatusCode.OK);
        (await ClaimAsync(second.Code)).Status.ShouldBe(HttpStatusCode.OK);
    }

    // I-02, I-10
    [Fact]
    public async Task KeyOfOneTransaction_usedForAnother_isRefusedAndChangesNothing()
    {
        var key = RequestKey();
        var first = await StartedAsync();
        (await StepAsync(first, "decline", key: key)).Status.ShouldBe(HttpStatusCode.OK);
        var second = await StartedAsync();

        var other = await StepAsync(second, "decline", key: key);
        var otherStep = await StepAsync(first, "authorize", key: key);

        other.Status.ShouldBe(HttpStatusCode.UnprocessableEntity);
        CodeOf(other).ShouldBe("idempotency_key_reused");
        otherStep.Status.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await StatusAsync(second)).ShouldBe("AwaitingAuthorization");
    }

    // I-01, I-03, C-01
    [Fact]
    public async Task OneCode_claimedByManyRequestsAtOnce_startsOneWithdrawal()
    {
        var session = await OpenAsync(Amount);

        // Too few to reach any limit, so every refusal has to come from the session.
        var answers = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => ClaimAsync(session.Code)));

        answers.Count(answer => answer.Status == HttpStatusCode.OK).ShouldBe(1);
        answers.Where(answer => answer.Status != HttpStatusCode.OK).ShouldAllBe(answer => answer.Status == HttpStatusCode.Conflict);
        await SettleAsync();
        (await CountAsync("transactions.withdrawals")).ShouldBe(1);
    }

    // C-03
    [Fact]
    public async Task EveryStepOfTheBank_sentAtOnce_leavesOneWinnerAndOneEnd()
    {
        for (var round = 0; round < 8; round++)
        {
            BankServer.Movements.Clear();
            var id = await StartedAsync();

            var steps = new[] { "authorize", "decline", "authorize", "decline", "authorize" };
            // A hold pays for one withdrawal only, so every round has its own.
            var consent = new { holdReference = $"hold-{round}", amount = Amount };
            var answers = await Task.WhenAll(steps.Select(step => StepAsync(id, step, step == "authorize" ? consent : null)));

            var winner = answers.Single(answer => answer.Status == HttpStatusCode.OK).Body.GetProperty("status").GetString();
            answers.Count(answer => answer.Status == HttpStatusCode.Conflict).ShouldBe(4);
            (await StatusAsync(id)).ShouldBe(winner);
            await SettleAsync();
            (await PendingAsync()).Count.ShouldBe(winner == "Authorized" ? 1 : 0);
            if (winner == "Authorized")
            {
                // The device must be free for the next round.
                (await StepAsync(id, "cancel")).Status.ShouldBe(HttpStatusCode.OK);
                await SettleAsync();
                BankServer.Movements.ShouldBe([$"release hold-{round}"]);
            }
        }
    }

    /// <summary>
    /// Requests that wait for one withdrawal must not take all connections, because the one that they wait for needs
    /// another connection to ask the Devices module.
    /// </summary>
    [Fact]
    public async Task CancelAmongHundredsOfOtherSteps_sentAtOnce_isNotBlockedByThem()
    {
        var id = await AuthorizedAsync();

        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var command = new NpgsqlCommand("SELECT 1 FROM transactions.withdrawals FOR UPDATE", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        // The cancellation is first in the line for the withdrawal, and all the others stand behind it.
        var cancel = StepAsync(id, "cancel");
        await WaitForLineAsync(1);
        var others = Enumerable.Range(0, 150).Select(_ => StepAsync(id, "decline")).ToList();
        await WaitForLineAsync(40);
        await transaction.CommitAsync(CancellationToken);
        var answers = await Task.WhenAll(others.Append(cancel));

        answers.ShouldAllBe(answer => answer.Status < HttpStatusCode.InternalServerError);
        await SettleAsync();
        (await StatusAsync(id)).ShouldBe("Reversed");
    }

    /// <summary>A few slow bodies of one device must not take the places of all the other clients.</summary>
    [Fact]
    public async Task ManyRequestsWithUnfinishedBodies_ofOneClient_doNotStopTheOthers()
    {
        var id = await StartedAsync();
        var gate = new TaskCompletionSource();
        var started = new CountdownEvent(60);
        var slow = Enumerable.Range(0, 60).Select(async _ =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/device/sessions") { Content = new UnfinishedBody(started, gate.Task) };
            request.Headers.Authorization = new("Bearer", Token);
            request.Headers.Add("Idempotency-Key", RequestKey());
            (await Caller.SendAsync(request, CancellationToken)).Dispose();
        }).ToList();
        started.Wait(TimeSpan.FromSeconds(10), CancellationToken).ShouldBeTrue();
        await Task.Delay(500, CancellationToken);

        var other = StepAsync(id, "decline");
        var first = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken));
        gate.SetResult();
        await Task.WhenAll(slow);
        started.Dispose();

        first.ShouldBeSameAs(other, "The other client waited for the bodies of this one.");
        (await other).Status.ShouldBe(HttpStatusCode.OK);
    }

    // A-02, A-13
    [Fact]
    public async Task TokenOfTheOtherSide_used_isForbidden()
    {
        var id = await StartedAsync();

        (await StepAsync(id, "", token: Token)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await StepAsync(id, "authorize", token: Token)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await SendJsonAsync(HttpMethod.Post, "/v1/device/sessions", Session(Amount), BankToken, RequestKey())).Status
            .ShouldBe(HttpStatusCode.Forbidden);
        (await StatusAsync(id)).ShouldBe("AwaitingAuthorization");
    }

    // A-09, A-10: QR-4, API-8, SYS-2
    [Fact]
    public async Task WholeWithdrawal_finished_leavesNoSecretInLogsTracesOrTheDatabase()
    {
        using var telemetry = new CapturedTelemetry();
        Server.Services.GetRequiredService<ILoggerFactory>().AddProvider(telemetry);
        const string Customer = "customer-7f3a91";
        var session = await OpenAsync(Amount);
        var claimKey = RequestKey();
        var body = new { token = session.Code, customerRef = Customer };
        var claimed = await SendJsonAsync(HttpMethod.Post, "/v1/partner/sessions/claim", body, BankToken, claimKey);
        await SendJsonAsync(HttpMethod.Post, "/v1/partner/sessions/claim", body, BankToken, claimKey);
        await SendJsonAsync(HttpMethod.Post, "/v1/partner/sessions/claim", new { token = session.Code, customerRef = Customer }, BankToken, RequestKey());
        var id = IdOf(claimed.Body);
        await StepAsync(id, "authorize");
        await SettleAsync();
        var command = await OnlyCommandAsync();
        (await ClaimAsync(command.CommandId)).EnsureSuccessStatusCode();
        (await ReportAsync(command)).EnsureSuccessStatusCode();
        await SettleAsync();
        (await StatusAsync(id)).ShouldBe("Completed");

        telemetry.ShouldNotContain(session.Code, Customer, BankToken, Token, TestIdentity.BankSecret, claimKey);
        var stored = await DatabaseAsync();
        stored.ShouldContain(id.ToString());
        stored.ShouldNotContain(session.Code);
        // Only the session keeps it, to recognize a repeated claim.
        (await DatabaseAsync(except: "sessions.qr_sessions")).ShouldNotContain(Customer);
        stored.ShouldNotContain(Convert.ToHexStringLower(Encoding.UTF8.GetBytes(session.Code)));
    }

    // E-01, E-02, E-05, E-06
    [Theory]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":0,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":-1,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":1.5,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":9223372036854775808,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":50000,"currency":"USD"}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":50000,"currency":"pln"}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":{"minorUnits":50000}}""")]
    [InlineData("""{"operationType":"Withdrawal","amount":null}""")]
    [InlineData("""{"operationType":"Withdrawal"}""")]
    [InlineData("""{"operationType":"Deposit","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":"Robbery","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":7,"amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationType":null,"amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{")]
    public async Task BrokenSessionRequest_sent_isMistakeOfTheDevice(string body)
    {
        ShouldBeMistake(await SendTextAsync("/v1/device/sessions", body, Token));
    }

    [Theory]
    [InlineData("""{"holdReference":"","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"holdReference":null,"amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"holdReference":"a\u0000b","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"holdReference":"a\nb","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"holdReference":"\ud800","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"holdReference":"hold-1"}""")]
    [InlineData("""{"holdReference":"hold-1","amount":null}""")]
    [InlineData("""{"holdReference":"hold-1","amount":{"minorUnits":"fifty","currency":"PLN"}}""")]
    [InlineData("null")]
    [InlineData("")]
    public async Task BrokenConsent_sent_isMistakeOfTheBankAndChangesNothing(string body)
    {
        var id = await StartedAsync();

        ShouldBeMistake(await SendTextAsync($"/v1/partner/transactions/{id}/authorize", body, BankToken));

        (await StatusAsync(id)).ShouldBe("AwaitingAuthorization");
    }

    [Theory]
    [InlineData("""{"token":null,"customerRef":"c"}""")]
    [InlineData("""{"customerRef":"c"}""")]
    [InlineData("""{"token":"{code}"}""")]
    [InlineData("""{"token":"{code}","customerRef":null}""")]
    [InlineData("""{"token":"{code}","customerRef":""}""")]
    [InlineData("""{"token":"{code}","customerRef":"a\u0000b"}""")]
    [InlineData("""{"token":"{code}","customerRef":"\ud800"}""")]
    public async Task BrokenClaim_sent_isMistakeOfTheBankAndKeepsTheCode(string body)
    {
        var session = await OpenAsync(Amount);

        ShouldBeMistake(await SendTextAsync("/v1/partner/sessions/claim", body.Replace("{code}", session.Code, StringComparison.Ordinal), BankToken));

        (await ClaimAsync(session.Code)).Status.ShouldBe(HttpStatusCode.OK);
    }

    // I-04
    [Theory]
    [InlineData("/v1/device/sessions")]
    [InlineData("/v1/device/sessions/{session}/cancel")]
    [InlineData("/v1/partner/sessions/claim")]
    [InlineData("/v1/partner/transactions/{id}/authorize")]
    [InlineData("/v1/partner/transactions/{id}/decline")]
    [InlineData("/v1/partner/transactions/{id}/cancel")]
    public async Task ChangeWithoutKey_sent_isRefusedWithoutEffect(string path)
    {
        var session = await OpenAsync(Amount);
        var id = IdOf((await ClaimAsync(session.Code)).Body);
        var address = path.Replace("{session}", session.Id.ToString(), StringComparison.Ordinal)
            .Replace("{id}", id.ToString(), StringComparison.Ordinal);

        var answer = await SendJsonAsync(
            HttpMethod.Post, address, new { holdReference = "h", amount = Amount, operationType = "Withdrawal", token = "t", customerRef = "c" },
            path.Contains("device", StringComparison.Ordinal) ? Token : BankToken, key: null);

        ShouldBeMistake(answer);
        CodeOf(answer).ShouldBe("idempotency_key_required");
        (await StatusAsync(id)).ShouldBe("AwaitingAuthorization");
    }

    private static object Session(object amount) => new { operationType = "Withdrawal", amount };

    private static void ShouldBeMistake(ApiAnswer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.BadRequest, answer.Body.GetRawText());
        CodeOf(answer).ShouldNotBeNullOrEmpty();
        answer.Body.GetRawText().ShouldNotContain("Exception");
    }

    private async Task<(Guid Id, string Code)> OpenAsync(object amount)
    {
        var opened = await SendJsonAsync(HttpMethod.Post, "/v1/device/sessions", Session(amount), Token, RequestKey());
        opened.Status.ShouldBe(HttpStatusCode.OK, opened.Body.GetRawText());

        return (opened.Body.GetProperty("sessionId").GetGuid(), opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..]);
    }

    private async Task<Guid> StartedAsync() => IdOf((await ClaimAsync((await OpenAsync(Amount)).Code)).Body);

    private async Task<Guid> AuthorizedAsync()
    {
        var id = await StartedAsync();
        (await StepAsync(id, "authorize")).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();

        return id;
    }

    /// <summary>What the device learns by asking for its commands.</summary>
    private async Task<DispenseOrder> OnlyCommandAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, "/v1/device/commands/pending", null, Token);
        var command = (await JsonAsync(response)).EnumerateArray().ShouldHaveSingleItem();

        return new DispenseOrder(
            command.GetProperty("commandId").GetGuid(),
            new TransactionId(IdOf(command)),
            new DeviceId(Device),
            command.GetProperty("amount").Deserialize<Money>(),
            command.GetProperty("claimDeadline").GetDateTimeOffset());
    }

    private async Task<ApiAnswer> SendTextAsync(string path, string body, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new("Bearer", token);
        request.Headers.Add("Idempotency-Key", RequestKey());
        using var response = await Caller.SendAsync(request, CancellationToken);

        return new ApiAnswer(response.StatusCode, await JsonAsync(response), null);
    }

    /// <summary>Waits until so many requests stand in the line for a locked row.</summary>
    private async Task WaitForLineAsync(int length)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock'", connection);
        for (var attempt = 0; attempt < 200 && (long)(await command.ExecuteScalarAsync(CancellationToken))! < length; attempt++)
        {
            await Task.Delay(50, CancellationToken);
        }
    }

    private async Task<long> CountAsync(string table)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", connection);

        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    /// <summary>Every row of every module as text. Binary columns are written as hexadecimal digits.</summary>
    private async Task<string> DatabaseAsync(string? except = null)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            """
            SELECT format('%I.%I', table_schema, table_name) FROM information_schema.tables
            WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('pg_catalog', 'information_schema')
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync(CancellationToken))
        {
            while (await reader.ReadAsync(CancellationToken))
            {
                tables.Add(reader.GetString(0));
            }
        }

        var text = new StringBuilder();
        foreach (var table in tables.Where(table => table != except))
        {
            await using var command = new NpgsqlCommand($"SELECT coalesce(string_agg(t::text, E'\\n'), '') FROM {table} t", connection);
            text.AppendLine((string)(await command.ExecuteScalarAsync(CancellationToken))!);
        }

        return text.ToString();
    }

    /// <summary>Sends the first byte and keeps the rest until the gate opens.</summary>
    private sealed class UnfinishedBody(CountdownEvent started, Task gate) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync("{"u8.ToArray());
            await stream.FlushAsync();
            started.Signal();
            await gate;
            await stream.WriteAsync("}"u8.ToArray());
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 2;

            return true;
        }
    }
}
