extern alias BackOffice;

using BackOffice::CashBridge.BackOffice.Platform;
using BackOffice::CashBridge.BackOffice.Transactions;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using CashBridge.Ui;
using Microsoft.Extensions.DependencyInjection;
using Money = CashBridge.SharedKernel.Money;
using SessionState = BackOffice::CashBridge.BackOffice.Identity.SessionState;

namespace CashBridge.IntegrationTests.BackOffice;

/// <summary>The BackOffice and the real API have to agree on addresses, parameters and names.</summary>
public sealed class AdminApiTests(PostgresFixture postgres) : BackOfficeTest(postgres)
{
    private const string Why = "The camera shows it clearly.";
    private const string FirstPage = "sort=amount&order=asc&atm=019b6a00-0000-7000-8000-000000000001&bank=019b6a00-0000-7000-8000-00000000000a";

    [Theory]
    [InlineData("")]
    [InlineData("?state=attention")]
    [InlineData("?state=in-progress&period=7d")]
    [InlineData("?state=completed&period=30d&page=3")]
    [InlineData("?state=no-payout&period=custom&from=2026-12-01&to=2026-12-01")]
    [InlineData("?period=custom&from=0001-01-01&to=9999-12-31")]
    [InlineData("?period=custom&from=9999-12-31&to=9999-12-31")]
    [InlineData("?" + FirstPage)]
    [InlineData("?number=019b6a4f-7c21")]
    [InlineData("?number=019b6a4f-7c21-7d3e-9a10-5b2f6c8e4d17&" + FirstPage)]
    public async Task EveryFilter_sentToTheApi_isAccepted(string address)
    {
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var api = OpenScreen().Api;
        var filter = TransactionFilter.Parse(address);
        var atms = filter.AtmId is { } atm ? new[] { atm, Guid.NewGuid() } : null;

        (await api.GetTransactionsAsync(filter.ToApiQuery(Api.Clock.GetUtcNow(), atms), CancellationToken)).Total.ShouldBe(0);
        (await api.CountTransactionsAsync(filter.ToPeriodQuery(Api.Clock.GetUtcNow()), CancellationToken)).Counts.Values.Sum().ShouldBe(0);
    }

    [Fact]
    public async Task Withdrawal_read_hasEverythingThatTheScreensShow()
    {
        var withdrawal = await SeedAsync();
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var api = OpenScreen().Api;

        var item = (await api.GetTransactionsAsync(new TransactionFilter().ToApiQuery(Api.Clock.GetUtcNow(), null), CancellationToken))
            .Items.ShouldHaveSingleItem();
        var details = await api.FindTransactionAsync(withdrawal.Id.Value, CancellationToken);

        item.Status.ShouldBe(TransactionStatus.Capturing);
        item.Amount.ShouldBe(new(50_000, "PLN"));
        item.DispensedAmount.ShouldBe(new(30_000, "PLN"));
        details.ShouldNotBeNull();
        details.Id.ShouldBe(item.Id);
        details.HoldReference.ShouldBe("hold-1");
        details.CommandId.ShouldBe(withdrawal.CommandId);
        details.ProviderOperationId.ShouldBe(withdrawal.ProviderOperationId);
        details.NextProviderAttemptAt.ShouldNotBeNull();
        details.History.Select(entry => entry.Name).ShouldBe(["authorized", "dispensing_started", "dispensed"]);
        details.History[2].Amount.ShouldBe(new(30_000, "PLN"));
        var names = await NameDirectory.LoadAsync(api, CancellationToken);
        names.ParticipantName(item.ProviderId).ShouldBe("Other Provider");
        names.ClientName("other-provider").ShouldBe("Other Provider");
        names.Operators.ShouldContain(owner => owner.Name == "Operator <script>");
        (await api.FindTransactionAsync(Guid.NewGuid(), CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task Case_decidedStepByStep_isUnderstoodByBothSides()
    {
        var withdrawal = await SeedCaseAsync();
        await Employee.SignInAsync(Home, "olga", StaffPassword);
        var api = OpenScreen().Api;
        var item = (await api.GetCasesAsync(closed: false, page: 1, pageSize: 25, CancellationToken)).Items.ShouldHaveSingleItem();
        var opened = await api.FindCaseAsync(item.Id, CancellationToken);

        opened.ShouldNotBeNull();
        (opened.TransactionId, opened.ProviderId, opened.Reason, opened.Status, opened.Amount)
            .ShouldBe((withdrawal.Id.Value, OtherProvider.Value, "ReportMissing", CaseStatus.Open, new(50_000, "PLN")));
        opened.AllowedDecisions.ShouldBe([DecisionKind.CashDispensed, DecisionKind.NothingDispensed, DecisionKind.SettledOutside]);
        opened.Platform.Dispensed.ShouldBeNull();
        opened.Bank.Held.ShouldBe(new(50_000, "PLN"));

        var step = new CaseStep(
            "propose",
            new { opened.Version, decision = DecisionKind.CashDispensed, dispensed = new { minorUnits = 30_000, currency = "PLN" }, justification = Why },
            Guid.NewGuid());
        var proposed = (await api.ChangeCaseAsync(item.Id, step, CancellationToken)).Case;
        proposed.ShouldNotBeNull();
        // The answer was lost and the person sent it again.
        (await api.ChangeCaseAsync(item.Id, step, CancellationToken)).Case?.Version.ShouldBe(proposed.Version);
        var proposal = proposed.Proposals.ShouldHaveSingleItem();
        (proposal.Status, proposal.Dispensed, proposal.Justification, proposal.AuthorName).ShouldBe((ProposalStatus.Waiting, new(30_000, "PLN"), Why, "olga"));
        // The screen compares these two to tell whose proposal it is.
        proposal.AuthorId.ShouldBe(Session.Ticket.Principal.FindFirst("sub")?.Value);

        (await RefusalAsync("propose", new { opened.Version, decision = "SettledOutside", justification = Why })).ShouldBe("case_changed");
        (await RefusalAsync("approve", new { proposed.Version })).ShouldBe("own_proposal");
        var free = (await api.ChangeCaseAsync(item.Id, new("take-back", new { proposed.Version }, Guid.NewGuid()), CancellationToken)).Case;
        free.ShouldNotBeNull().Proposals.ShouldHaveSingleItem().Status.ShouldBe(ProposalStatus.Withdrawn);
        (await RefusalAsync("propose", new { free.Version, decision = "SettledOutside", justification = "short" })).ShouldBe("invalid_justification");
        (await api.FindCaseAsync(Guid.NewGuid(), CancellationToken)).ShouldBeNull();

        async Task<string?> RefusalAsync(string name, object body) =>
            (await api.ChangeCaseAsync(item.Id, new(name, body, Guid.NewGuid()), CancellationToken)).Refusal;
    }

    [Fact]
    public async Task Auditor_decidingAnyway_isRefusedAndStaysSignedIn()
    {
        await SeedCaseAsync();
        await Employee.SignInAsync(Home, "adam", StaffPassword);
        var (api, watch) = OpenScreen();
        var item = (await api.GetCasesAsync(closed: false, page: 1, pageSize: 25, CancellationToken)).Items.ShouldHaveSingleItem();
        var opened = await api.FindCaseAsync(item.Id, CancellationToken);
        var body = new { opened!.Version, decision = "NothingDispensed", justification = Why };

        (await api.ChangeCaseAsync(item.Id, new("propose", body, Guid.NewGuid()), CancellationToken)).Refusal.ShouldBe("forbidden");

        (await api.FindCaseAsync(item.Id, CancellationToken))!.Proposals.ShouldBeEmpty();
        watch.State.ShouldBe(SessionState.Active);
    }

    /// <summary>The ATM took the command over and has said nothing since.</summary>
    private async Task<WithdrawalTransaction> SeedCaseAsync()
    {
        var withdrawal = await SeedAsync(isSilent: true);
        while ((await ApiHost.Services.GetRequiredService<OutboxDispatcher<TransactionsDbContext>>().DispatchBatchAsync(CancellationToken)) > 0)
        {
        }

        return withdrawal;
    }

    private async Task<WithdrawalTransaction> SeedAsync(bool isSilent = false)
    {
        var (now, times, amount) = (Api.Clock.GetUtcNow(), new WithdrawalTimes(), new Money(50_000, Currency.PLN));
        var withdrawal = WithdrawalTransaction.From(new SessionClaimed(
            SessionId.New(), TransactionId.New(), DeviceId.New(), OtherProvider, OperationType.Withdrawal, amount, now), times);
        withdrawal.Authorize("hold-1", amount, "client:other-provider", now, times).IsSuccess.ShouldBeTrue();
        withdrawal.StartDispensing("device:1", now, times).IsSuccess.ShouldBeTrue();
        if (isSilent)
        {
            withdrawal.PassDeadline(now, times).IsSuccess.ShouldBeTrue();
            withdrawal.PassDeadline(now, times).IsSuccess.ShouldBeTrue();
        }
        else
        {
            withdrawal.ReportDispense(new Money(30_000, Currency.PLN), "device:1", now).IsSuccess.ShouldBeTrue();
            // No worker of the API takes it during the test.
            withdrawal.ReserveProviderAttempt(now.AddHours(1));
        }

        await using var scope = ApiHost.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TransactionsDbContext>();
        context.Add(withdrawal);
        await context.SaveChangesAsync(CancellationToken);

        return withdrawal;
    }
}
