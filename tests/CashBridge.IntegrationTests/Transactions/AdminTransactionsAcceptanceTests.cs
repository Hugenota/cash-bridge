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

/// <summary>What an employee relies on: the list says exactly what the filters ask for, and the details never contradict themselves.</summary>
public sealed class AdminTransactionsAcceptanceTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    private const string List = "/admin/transactions";

    [Fact]
    public async Task ManyCombinationsOfFilters_asked_giveTheSameAsAPlainComparison()
    {
        var random = new Random(7);
        var start = Api.Clock.GetUtcNow();
        Guid[] devices = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        Guid[] banks = [Guid.NewGuid(), Guid.NewGuid()];
        var statuses = Enum.GetValues<WithdrawalStatus>();
        var rows = new List<Row>();
        for (var i = 0; i < 80; i++)
        {
            rows.Add(await SeedAsync(
                statuses[random.Next(statuses.Length)],
                new Money(random.Next(1, 5) * 10_000, random.Next(2) == 0 ? Currency.PLN : Currency.EUR),
                devices[random.Next(3)],
                banks[random.Next(2)],
                start - TimeSpan.FromSeconds(random.Next(12) * 20)));
        }

        for (var round = 0; round < 60; round++)
        {
            var query = new List<string>();
            IEnumerable<Row> expected = rows;
            if (random.Next(2) == 0)
            {
                var wanted = random.GetItems(statuses, 3).Distinct().Select(status => status.ToString()).ToList();
                query.AddRange(wanted.Select(status => $"status={status}"));
                expected = expected.Where(row => wanted.Contains(row.VisibleAt(start)));
            }

            if (random.Next(2) == 0)
            {
                var wanted = random.GetItems(devices, 2).Distinct().ToList();
                query.AddRange(wanted.Select(device => $"deviceId={device}"));
                expected = expected.Where(row => wanted.Contains(row.Device));
            }

            if (random.Next(3) == 0)
            {
                var wanted = banks[random.Next(2)];
                query.Add($"providerId={wanted}");
                expected = expected.Where(row => row.Bank == wanted);
            }

            if (random.Next(2) == 0)
            {
                var (from, to) = (start.AddSeconds(-20 * random.Next(6, 12)), start.AddSeconds(-20 * random.Next(0, 6)));
                query.AddRange([$"from={Text(from)}", $"to={Text(to)}"]);
                expected = expected.Where(row => row.CreatedAt >= from && row.CreatedAt < to);
            }

            var (byAmount, ascending) = (random.Next(2) == 0, random.Next(2) == 0);
            query.AddRange([$"sort={(byAmount ? "amount" : "createdAt")}", $"direction={(ascending ? "asc" : "desc")}"]);
            var wantedIds = expected.Select(row => row.Id).ToHashSet();
            var shown = new List<JsonElement>();
            for (var page = 1; ; page++)
            {
                var answer = await ReadAsync($"?{string.Join('&', query)}&pageSize=17&page={page}");
                answer.GetProperty("total").GetInt32().ShouldBe(wantedIds.Count, string.Join('&', query));
                var items = answer.GetProperty("items").EnumerateArray().ToList();
                shown.AddRange(items);
                if (items.Count < 17)
                {
                    break;
                }
            }

            shown.Select(IdIn).ShouldBe(wantedIds, ignoreOrder: true, string.Join('&', query));
            var keys = shown.ConvertAll(item => byAmount
                ? item.GetProperty("amount").GetProperty("minorUnits").GetInt64()
                : item.GetProperty("createdAt").GetDateTimeOffset().Ticks);
            // Every currency is a group of its own, so the order holds inside a group.
            var groups = shown.Select((item, i) => (Currency: byAmount ? item.GetProperty("amount").GetProperty("currency").GetString() : "", Key: keys[i]))
                .GroupBy(item => item.Currency, item => item.Key);
            foreach (var group in groups)
            {
                group.ShouldBe(ascending ? group.Order() : group.OrderDescending());
            }
        }
    }

    [Fact]
    public async Task Details_readWhileTheWithdrawalMoves_neverContradictTheirHistory()
    {
        var seen = new HashSet<string>();
        for (var round = 0; round < 4; round++)
        {
            var id = await StartedAsync();
            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 2).Select(async _ =>
            {
                var statuses = new List<string>();
                // The limit of requests is the same for everybody, so the readers must not use all of it.
                while (!stop.IsCancellationRequested && statuses.Count < 25)
                {
                    var details = await ReadAsync($"/{id}");
                    var status = details.GetProperty("status").GetString()!;
                    var history = details.GetProperty("history").EnumerateArray().ToList();
                    history.Select(entry => entry.GetProperty("sequence").GetInt32()).ShouldBe(Enumerable.Range(1, history.Count));
                    status.ShouldBe(history.Count == 0 ? "AwaitingAuthorization" : history[^1].GetProperty("to").GetString());
                    statuses.Add(status);
                }

                return statuses;
            }).ToList();

            (await StepAsync(id, "authorize", new { holdReference = $"hold-{round}", amount = Amount })).Status.ShouldBe(HttpStatusCode.OK);
            (await StepAsync(id, "cancel")).Status.ShouldBe(HttpStatusCode.OK);
            await SettleAsync();
            await stop.CancelAsync();
            seen.UnionWith((await Task.WhenAll(readers)).SelectMany(statuses => statuses));
        }

        seen.Count.ShouldBeGreaterThan(1);
    }

    private static Guid IdIn(JsonElement item) => item.GetProperty("id").GetGuid();

    private static string Text(DateTimeOffset time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private async Task<Guid> StartedAsync()
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());

        return IdOf((await ClaimAsync(opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..])).Body);
    }

    private async Task<Row> SeedAsync(WithdrawalStatus status, Money amount, Guid device, Guid bank, DateTimeOffset createdAt)
    {
        var withdrawal = WithdrawalTransaction.From(
            new SessionClaimed(
                SessionId.New(), TransactionId.New(), new DeviceId(device), new ParticipantId(bank), OperationType.Withdrawal, amount, createdAt),
            new WithdrawalTimes());
        await QueryAsync(async context =>
        {
            context.Add(withdrawal);
            await context.SaveChangesAsync(CancellationToken);

            return await context.Withdrawals.Where(w => w.Id == withdrawal.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.Status, status), CancellationToken);
        });

        return new Row(withdrawal.Id.Value, status, device, bank, createdAt);
    }

    private async Task<JsonElement> ReadAsync(string path)
    {
        using var response = await AdminAsync(HttpMethod.Get, List + path);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, path);

        return await JsonAsync(response);
    }

    private sealed record Row(Guid Id, WithdrawalStatus Status, Guid Device, Guid Bank, DateTimeOffset CreatedAt)
    {
        /// <summary>From the plan: a consent is possible for 120 seconds.</summary>
        public string VisibleAt(DateTimeOffset now) =>
            Status == WithdrawalStatus.AwaitingAuthorization && now - CreatedAt >= TimeSpan.FromSeconds(120) ? "Expired" : Status.ToString();
    }
}
