using System.Globalization;
using System.Net;
using System.Text.Json;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.IntegrationTests.Transactions;

public sealed class AdminTransactionsTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    private const string List = "/admin/transactions";

    private static readonly Money Zlotys = new(50_000, Currency.PLN);

    protected override Dictionary<string, string?> Settings() => new(base.Settings())
    {
        ["Identity:Users:olga:Role"] = "Operations",
        ["Identity:Users:olga:Password"] = TestIdentity.AdminPassword,
        ["Identity:Users:adam:Role"] = "Auditor",
        ["Identity:Users:adam:Password"] = TestIdentity.AdminPassword,
    };

    [Theory]
    [InlineData("")]
    [InlineData("/counts")]
    [InlineData("/019b0000-0000-7000-8000-000000000001")]
    public async Task Transactions_readByAnybodyElse_areRefused(string path)
    {
        using (var nobody = await SendAsync(HttpMethod.Get, List + path, null, null))
        {
            nobody.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        foreach (var token in new[] { BankToken, Token })
        {
            using var partner = await SendAsync(HttpMethod.Get, List + path, null, token);
            partner.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        foreach (var user in new[] { TestIdentity.AdminName, "olga", "adam" })
        {
            using var staff = await SendAsync(HttpMethod.Get, List + path, null, await StaffTokenAsync(user, TestIdentity.AdminPassword));
            staff.StatusCode.ShouldBe(path.Length > 10 ? HttpStatusCode.NotFound : HttpStatusCode.OK, user);
        }
    }

    [Fact]
    public async Task Withdrawal_finished_showsItsWholeHistoryAndNoSecrets()
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());
        var code = opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..];
        var id = IdOf((await ClaimAsync(code)).Body);
        await StepAsync(id, "authorize");
        await SettleAsync();
        await StepAsync(id, "cancel");
        await SettleAsync();

        var details = await ReadAsync($"/{id}");

        details.EnumerateObject().Select(field => field.Name).ShouldBe(
        [
            "id", "status", "amount", "dispensedAmount", "retractedAmount", "deviceId", "providerId", "createdAt", "expiresAt", "holdReference", "commandId",
            "claimDeadline", "providerOperationId", "providerAttempts", "nextProviderAttemptAt", "reconciliationReason", "history",
        ]);
        details.GetProperty("id").GetGuid().ShouldBe(id);
        details.GetProperty("status").GetString().ShouldBe("Reversed");
        details.GetProperty("amount").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
        details.GetProperty("dispensedAmount").ValueKind.ShouldBe(JsonValueKind.Null);
        details.GetProperty("deviceId").GetGuid().ShouldBe(Device);
        details.GetProperty("providerId").GetGuid().ShouldBe(TestIdentity.Bank.Value);
        details.GetProperty("holdReference").GetString().ShouldBe("hold-1");
        var history = details.GetProperty("history").EnumerateArray().ToList();
        history.Select(entry => entry.GetProperty("name").GetString()).ShouldBe(["authorized", "command_withdrawn", "provider_confirmed"]);
        history.Select(entry => entry.GetProperty("sequence").GetInt32()).ShouldBe([1, 2, 3]);
        history[0].EnumerateObject().Select(field => field.Name).ShouldBe(
            ["sequence", "name", "from", "to", "actor", "occurredAt", "amount", "reason", "retracted", "journalSequence"]);
        history[0].GetProperty("actor").GetString().ShouldBe($"client:{TestIdentity.BankClientId}");

        var item = (await ReadAsync("")).GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        item.EnumerateObject().Select(field => field.Name).ShouldBe(
            ["id", "status", "amount", "dispensedAmount", "deviceId", "providerId", "createdAt"]);
        foreach (var text in new[] { details.ToString(), item.ToString() })
        {
            text.ShouldNotContain("customer-1");
            text.ShouldNotContain(code);
        }
    }

    [Fact]
    public async Task Status_shownAndFilteredAndCounted_isTheSameEverywhere()
    {
        var expected = new Dictionary<Guid, string>();
        foreach (var status in Enum.GetValues<WithdrawalStatus>())
        {
            expected[await SeedAsync(status)] = status.ToString();
        }

        // Nobody has saved this expiration yet.
        var late = await SeedAsync(WithdrawalStatus.AwaitingAuthorization, age: TimeSpan.FromSeconds(120));
        expected[late] = "Expired";

        (await ReadAsync($"/{late}")).GetProperty("status").GetString().ShouldBe("Expired");
        var all = await ItemsAsync("?pageSize=100");
        all.ToDictionary(item => item.GetProperty("id").GetGuid(), item => item.GetProperty("status").GetString()!).ShouldBe(expected, ignoreOrder: true);
        var counts = (await ReadAsync("/counts")).GetProperty("counts");
        counts.EnumerateObject().Select(count => count.Name).ShouldBe(Enum.GetNames<WithdrawalStatus>());
        foreach (var status in Enum.GetNames<WithdrawalStatus>())
        {
            var ids = expected.Where(pair => pair.Value == status).Select(pair => pair.Key).ToList();
            (await IdsAsync($"?status={status}")).ShouldBe(ids, ignoreOrder: true, status);
            counts.GetProperty(status).GetInt32().ShouldBe(ids.Count, status);
        }

        (await IdsAsync("?status=Expired&status=AwaitingAuthorization&status=Completed")).Count.ShouldBe(4);
    }

    [Fact]
    public async Task Filters_together_narrowTheList()
    {
        var (device, other, bank) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var first = await SeedAsync(device: device, bank: bank, age: TimeSpan.FromMinutes(10));
        var second = await SeedAsync(device: other, bank: bank, age: TimeSpan.FromMinutes(5));
        var third = await SeedAsync(device: Guid.NewGuid());

        (await IdsAsync($"?deviceId={device}&deviceId={other}")).ShouldBe([second, first]);
        (await IdsAsync($"?deviceId={other}&providerId={bank}")).ShouldBe([second]);
        (await IdsAsync($"?deviceId={other}&providerId={Guid.NewGuid()}")).ShouldBeEmpty();
        var (from, to) = (Time(TimeSpan.FromMinutes(10)), Time(TimeSpan.FromMinutes(5)));
        (await IdsAsync($"?from={from}&to={to}")).ShouldBe([first]);
        (await IdsAsync($"?from={to}")).ShouldBe([third, second]);
        (await ReadAsync($"/counts?from={from}&to={to}")).GetProperty("counts").EnumerateObject().Sum(count => count.Value.GetInt32()).ShouldBe(1);
    }

    [Fact]
    public async Task Period_withAnotherZone_isTheSameMoment()
    {
        var id = await SeedAsync();
        var start = Api.Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(2));

        (await IdsAsync($"?from={Uri.EscapeDataString(start.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture))}")).ShouldBe([id]);
        (await IdsAsync($"?from={Uri.EscapeDataString(start.AddSeconds(1).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture))}")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Number_wholeOrShort_findsTheTransaction()
    {
        var first = await SeedAsync(id: Guid.Parse("019b0000-0000-7000-8000-000000000001"));
        var last = await SeedAsync(id: Guid.Parse("019b0000-0000-ffff-ffff-ffffffffffff"));
        await SeedAsync(id: Guid.Parse("019b0000-0001-0000-0000-000000000000"));

        (await IdsAsync("?number=019b0000-0000&direction=asc")).ShouldBe([first, last]);
        (await IdsAsync("?number=019B0000-0000&status=AwaitingAuthorization&pageSize=1&page=2")).ShouldBe([first]);
        (await IdsAsync($"?number={first}")).ShouldBe([first]);
        (await IdsAsync($"?number={Guid.NewGuid()}")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Pages_ofEqualValues_showEveryTransactionOnce()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            ids.Add(await SeedAsync());
        }

        foreach (var sort in new[] { "createdAt", "amount" })
        {
            var pages = new List<Guid>();
            for (var page = 1; page <= 3; page++)
            {
                var answer = await ReadAsync($"?sort={sort}&page={page}&pageSize=5");
                answer.GetProperty("total").GetInt32().ShouldBe(12);
                pages.AddRange(answer.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            }

            pages.ShouldBe(ids, ignoreOrder: true);
        }

        (await IdsAsync("?page=1000000&pageSize=100")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Amounts_sorted_neverMixCurrencies()
    {
        var euro = await SeedAsync(amount: new Money(15_000, Currency.EUR));
        var small = await SeedAsync(amount: new Money(10_000, Currency.PLN));
        var big = await SeedAsync(amount: new Money(20_000, Currency.PLN));

        (await IdsAsync("?sort=amount&direction=asc")).ShouldBe([euro, small, big]);
        (await IdsAsync("?sort=amount")).ShouldBe([euro, big, small]);
        (await IdsAsync("")).Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("search=x")]
    [InlineData("Status=Completed")]
    [InlineData("$filter=status eq 'Completed'")]
    [InlineData("status=")]
    [InlineData("status=completed")]
    [InlineData("status=8")]
    [InlineData("status=Completed,Reversed")]
    [InlineData("status=Completed&status=Unknown")]
    [InlineData("deviceId=1")]
    [InlineData("providerId=019b0000-0000-7000-8000-000000000001&providerId=019b0000-0000-7000-8000-000000000001")]
    [InlineData("number=019b0000")]
    [InlineData("number=019b0000-0000%25")]
    [InlineData("number=019b0000-0000%0A")]
    [InlineData("sort=status")]
    [InlineData("sort=createdAt desc")]
    [InlineData("direction=DESC")]
    [InlineData("page=0")]
    [InlineData("page=-1")]
    [InlineData("page=1000001")]
    [InlineData("page=99999999999999")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    [InlineData("pageSize= 5")]
    [InlineData("from=2026-12-30")]
    [InlineData("from=2026-12-30T10:00:00")]
    [InlineData("from=0001-01-01T00:00:00%2B14:00")]
    [InlineData("from=2026-12-30T10:00:00Z&to=2026-12-30T10:00:00Z")]
    [InlineData("from=2026-12-30T10:00:00Z&to=2026-12-29T10:00:00Z")]
    public async Task List_askedWithMistake_isRefused(string query)
    {
        using var response = await AdminAsync(HttpMethod.Get, $"{List}?{query}");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe("invalid_request");
    }

    [Theory]
    [InlineData("status=Completed")]
    [InlineData("page=1")]
    [InlineData("to=tomorrow")]
    public async Task Counts_askedWithAnythingButPeriod_areRefused(string query)
    {
        using var response = await AdminAsync(HttpMethod.Get, $"{List}/counts?{query}");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonAsync(response)).GetProperty("code").GetString().ShouldBe("invalid_request");
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00Z", "9999-12-31T23:59:59.9999999Z")]
    public async Task Period_ofAllTime_findsEverything(string from, string to)
    {
        var id = await SeedAsync();

        (await IdsAsync($"?from={from}&to={to}")).ShouldBe([id]);
    }

    private string Time(TimeSpan age) => (Api.Clock.GetUtcNow() - age).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private async Task<Guid> SeedAsync(
        WithdrawalStatus status = WithdrawalStatus.AwaitingAuthorization,
        TimeSpan age = default,
        Guid? id = null,
        Guid? device = null,
        Guid? bank = null,
        Money? amount = null)
    {
        var withdrawal = WithdrawalTransaction.From(
            new SessionClaimed(
                SessionId.New(),
                id is { } known ? new TransactionId(known) : TransactionId.New(),
                new DeviceId(device ?? Guid.NewGuid()),
                bank is { } provider ? new ParticipantId(provider) : TestIdentity.Bank,
                OperationType.Withdrawal,
                amount ?? Zlotys,
                Api.Clock.GetUtcNow() - age),
            new WithdrawalTimes());

        return await QueryAsync(async context =>
        {
            context.Add(withdrawal);
            await context.SaveChangesAsync(CancellationToken);
            await context.Withdrawals.Where(w => w.Id == withdrawal.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.Status, status), CancellationToken);

            return withdrawal.Id.Value;
        });
    }

    private async Task<JsonElement> ReadAsync(string path)
    {
        using var response = await AdminAsync(HttpMethod.Get, List + path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await JsonAsync(response);
    }

    private async Task<List<JsonElement>> ItemsAsync(string query)
    {
        var answer = await ReadAsync(query);

        return [.. answer.GetProperty("items").EnumerateArray()];
    }

    private async Task<List<Guid>> IdsAsync(string query) =>
        [.. (await ItemsAsync(query)).Select(item => item.GetProperty("id").GetGuid())];
}
