using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.IntegrationTests.Transactions;
using CashBridge.Reconciliation;
using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using CashBridge.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace CashBridge.IntegrationTests.Reconciliation;

/// <summary>What nobody can explain ends with a signed result or with the decision of two people, and with one movement of funds.</summary>
public sealed class ReconciliationTests(PostgresFixture postgres) : TransactionsApiTest(postgres)
{
    private const string Cases = "/admin/cases";
    private const string Why = "The camera shows it clearly.";

    private readonly Dictionary<string, string> _staff = [];

    protected override Dictionary<string, string?> Settings() => new(base.Settings())
    {
        ["Identity:Users:olga:Role"] = "Operations",
        ["Identity:Users:olga:Password"] = TestIdentity.AdminPassword,
        ["Identity:Users:oskar:Role"] = "Operations",
        ["Identity:Users:oskar:Password"] = TestIdentity.AdminPassword,
        ["Identity:Users:adam:Role"] = "Auditor",
        ["Identity:Users:adam:Password"] = TestIdentity.AdminPassword,
    };

    [Theory]
    [InlineData("CashDispensed", 30_000L, "Completed", "capture hold-1 30000 PLN")]
    [InlineData("NothingDispensed", null, "Reversed", "release hold-1")]
    [InlineData("SettledOutside", null, "SettledManually", null)]
    public async Task Decision_ofTwoPeople_isCarriedOutOnce(string decision, long? dispensed, string final, string? movement)
    {
        var order = await SilentAsync();
        var opened = await OnlyCaseAsync();
        opened.GetProperty("reason").GetString().ShouldBe("ReportMissing");
        opened.GetProperty("allowedDecisions").GetArrayLength().ShouldBe(3);

        var proposed = await ProposeAsync(opened, decision, dispensed);
        proposed.Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        (await TransactionAsync(order)).ShouldBe("ReconciliationRequired");
        BankServer.Requests.ShouldBeEmpty();

        var approved = await StepAsync("oskar", proposed.Body, "approve");
        approved.Status.ShouldBe(HttpStatusCode.OK);
        approved.Body.GetProperty("status").GetString().ShouldBe("Approved");
        await SettleAsync();

        (await TransactionAsync(order)).ShouldBe(final);
        BankServer.Movements.ShouldBe(movement is null ? [] : [movement]);
        var closed = await ReadAsync(opened.GetProperty("id").GetGuid());
        closed.GetProperty("status").GetString().ShouldBe("Closed");
        var proposal = closed.GetProperty("proposals").EnumerateArray().ShouldHaveSingleItem();
        closed.GetProperty("decisionId").GetGuid().ShouldBe(proposal.GetProperty("id").GetGuid());
        proposal.GetProperty("authorName").GetString().ShouldBe("olga");
        proposal.GetProperty("endedByName").GetString().ShouldBe("oskar");
        proposal.GetProperty("justification").GetString().ShouldBe(Why);
        (await ListAsync(closed: false)).ShouldBeEmpty();
        (await ListAsync(closed: true)).Count.ShouldBe(1);
    }

    // S-03
    [Fact]
    public async Task Command_afterTheDecision_cannotBeTakenAgain()
    {
        var order = await SilentAsync();
        await DecideAsync("NothingDispensed", null);

        using var again = await ClaimAsync(order.CommandId, Token);

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await JsonAsync(again)).GetProperty("code").GetString().ShouldBe("command_expired");
    }

    // S-13, S-18
    [Theory]
    [InlineData("NothingDispensed", null, 50_000, true)]
    [InlineData("NothingDispensed", null, 0, false)]
    [InlineData("CashDispensed", 30_000L, 50_000, true)]
    [InlineData("CashDispensed", 30_000L, 30_000, false)]
    [InlineData("SettledOutside", null, 50_000, true)]
    public async Task Result_afterTheDecision_opensNewCaseOnlyWhenItSaysSomethingElse(
        string decision, long? decided, long reported, bool isDisputed)
    {
        var order = await SilentAsync();
        await DecideAsync(decision, decided);
        var (status, movements) = (await TransactionAsync(order), BankServer.Movements.ToList());

        await ResultAsync(order, reported);

        (await TransactionAsync(order)).ShouldBe(status);
        BankServer.Movements.ShouldBe(movements);
        if (!isDisputed)
        {
            (await ListAsync(closed: false)).ShouldBeEmpty();
            return;
        }

        var late = await OnlyCaseAsync();
        late.GetProperty("reason").GetString().ShouldBe("LateResult");
        late.GetProperty("allowedDecisions").EnumerateArray().Select(kind => kind.GetString()).ShouldBe(["SettledOutside"]);
        (await ProposeAsync(late, "NothingDispensed", null)).Status.ShouldBe(HttpStatusCode.BadRequest);
        await DecideAsync("SettledOutside", null);
        (await TransactionAsync(order)).ShouldBe(status);
        BankServer.Movements.ShouldBe(movements);
        (await ListAsync(closed: false)).ShouldBeEmpty();
    }

    // S-01, S-02a
    [Theory]
    [InlineData(50_000, "Completed", "capture hold-1 50000 PLN")]
    [InlineData(0, "Reversed", "release hold-1")]
    public async Task SignedResult_arrivingLate_closesTheCaseWithoutAnybody(long dispensed, string final, string movement)
    {
        var order = await SilentAsync();
        var opened = await OnlyCaseAsync();
        await ProposeAsync(opened, "SettledOutside", null);

        await ResultAsync(order, dispensed);

        (await TransactionAsync(order)).ShouldBe(final);
        BankServer.Movements.ShouldBe([movement]);
        var closed = await ReadAsync(opened.GetProperty("id").GetGuid());
        closed.GetProperty("status").GetString().ShouldBe("Closed");
        closed.GetProperty("journalSequence").GetInt64().ShouldBe(7);
        closed.GetProperty("decisionId").ValueKind.ShouldBe(JsonValueKind.Null);
        closed.GetProperty("proposals")[0].GetProperty("status").GetString().ShouldBe("Outdated");
    }

    // S-15
    [Fact]
    public async Task Proposal_judgedByItsAuthor_isRefusedByTheApiAndByTheDatabase()
    {
        await SilentAsync();
        var proposed = (await ProposeAsync(await OnlyCaseAsync(), "NothingDispensed", null)).Body;

        foreach (var step in new[] { "approve", "reject" })
        {
            var refused = await StepAsync("olga", proposed, step);
            refused.Status.ShouldBe(HttpStatusCode.Forbidden);
            CodeOf(refused).ShouldBe("own_proposal");
        }

        var foreign = await StepAsync("oskar", proposed, "take-back");
        foreign.Status.ShouldBe(HttpStatusCode.Forbidden);
        CodeOf(foreign).ShouldBe("foreign_proposal");

        (await FailureOfAsync("UPDATE reconciliation.proposals SET status = 'Approved', ended_by_id = author_id")).ShouldContain("ck_proposals_four_eyes");
        (await FailureOfAsync("UPDATE reconciliation.proposals SET status = 'Approved'")).ShouldContain("ck_proposals_four_eyes");
        (await FailureOfAsync("UPDATE reconciliation.proposals SET author_id = 'x'")).ShouldContain("append-only");
        (await FailureOfAsync("DELETE FROM reconciliation.proposals")).ShouldContain("append-only");
        (await FailureOfAsync("UPDATE reconciliation.case_evidence SET reason = 'x'")).ShouldContain("append-only");
    }

    [Theory]
    [InlineData("take-back", "olga", "Withdrawn")]
    [InlineData("reject", "oskar", "Rejected")]
    public async Task Proposal_ended_leavesTheCaseOpenForAnotherOne(string step, string who, string status)
    {
        await SilentAsync();
        var proposed = (await ProposeAsync(await OnlyCaseAsync(), "NothingDispensed", null)).Body;

        var ended = await StepAsync(who, proposed, step);

        ended.Status.ShouldBe(HttpStatusCode.OK);
        ended.Body.GetProperty("status").GetString().ShouldBe("Open");
        ended.Body.GetProperty("proposals")[0].GetProperty("status").GetString().ShouldBe(status);
        var second = await ProposeAsync(ended.Body, "CashDispensed", 50_000, "oskar");
        (await StepAsync("olga", second.Body, "approve")).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
    }

    // S-16
    [Fact]
    public async Task Approvals_sentAtOnce_makeOneDecision()
    {
        await SilentAsync();
        var proposed = (await ProposeAsync(await OnlyCaseAsync(), "NothingDispensed", null)).Body;

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => StepAsync("oskar", proposed, i % 2 == 0 ? "approve" : "reject")));

        answers.Count(answer => answer.Status == HttpStatusCode.OK).ShouldBe(1);
        answers.Where(answer => answer.Status != HttpStatusCode.OK).ShouldAllBe(answer => CodeOf(answer) == "case_changed");
        await SettleAsync();
        BankServer.Movements.Count.ShouldBeLessThanOrEqualTo(1);
    }

    // S-17: whatever comes first, the funds move once.
    [Fact]
    public async Task ApprovalAndResult_atOnce_neverMoveTheFundsTwice()
    {
        for (var round = 0; round < 10; round++)
        {
            BankServer.Movements.Clear();
            var order = await SilentAsync($"hold-{round}");
            var proposed = (await ProposeAsync(await OnlyCaseAsync(), "NothingDispensed", null)).Body;

            await Task.WhenAll(StepAsync("oskar", proposed, "approve"), SendResultAsync(order, 50_000));
            await SettleAsync();

            BankServer.Movements.Count.ShouldBe(1);
            var isReleased = BankServer.Movements.Single().StartsWith("release", StringComparison.Ordinal);
            (await TransactionAsync(order)).ShouldBe(isReleased ? "Reversed" : "Completed");
            // Funds released for cash that came out must stay visible.
            (await ListAsync(closed: false)).Count.ShouldBe(isReleased ? 1 : 0);
            if (isReleased)
            {
                await DecideAsync("SettledOutside", null);
            }
        }
    }

    /// <summary>The result is already in the other module, but nobody here has heard about it yet.</summary>
    [Fact]
    public async Task Decision_madeWhileTheResultIsOnItsWay_isNotCarriedOut()
    {
        var order = await SilentAsync();
        var proposed = (await ProposeAsync(await OnlyCaseAsync(), "NothingDispensed", null)).Body;
        await SendResultAsync(order, 50_000);
        (await StepAsync("oskar", proposed, "approve")).Status.ShouldBe(HttpStatusCode.OK);

        await Server.Services.GetRequiredService<OutboxDispatcher<ReconciliationDbContext>>().DispatchBatchAsync(CancellationToken);

        var reopened = await OnlyCaseAsync();
        reopened.GetProperty("status").GetString().ShouldBe("Open");
        reopened.GetProperty("proposals")[0].GetProperty("status").GetString().ShouldBe("Outdated");
        await SettleAsync();
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
        (await ListAsync(closed: false)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Decision_approvedBeforeAnotherResultArrived_isNotCarriedOut()
    {
        var order = await ClaimedAsync("hold-1");
        await ResultAsync(order, 50_001);
        var proposed = (await ProposeAsync(await OnlyCaseAsync(), "CashDispensed", 50_000)).Body;
        (await StepAsync("oskar", proposed, "approve")).Status.ShouldBe(HttpStatusCode.OK);
        await SendResultAsync(order, 20_000);
        await Server.Services.GetRequiredService<OutboxDispatcher<CashBridge.Devices.DevicesDbContext>>().DispatchBatchAsync(CancellationToken);

        await SettleAsync();

        BankServer.Movements.ShouldBeEmpty();
        (await TransactionAsync(order)).ShouldBe("ReconciliationRequired");
        var reopened = await OnlyCaseAsync();
        reopened.GetProperty("status").GetString().ShouldBe("Open");
        reopened.GetProperty("proposals")[0].GetProperty("status").GetString().ShouldBe("Outdated");
        reopened.GetProperty("evidence").GetArrayLength().ShouldBe(2);
    }

    /// <summary>The messages about one transaction may change their order when a delivery fails.</summary>
    [Fact]
    public async Task LateResult_heardBeforeTheSettlement_getsItsOwnCase()
    {
        var order = await SilentAsync();
        var first = (await ProposeAsync(await OnlyCaseAsync(), "NothingDispensed", null)).Body;
        (await StepAsync("oskar", first, "approve")).Status.ShouldBe(HttpStatusCode.OK);
        await Server.Services.GetRequiredService<OutboxDispatcher<ReconciliationDbContext>>().DispatchBatchAsync(CancellationToken);
        await ExecuteAsync("UPDATE transactions.outbox_messages SET status = 'Dead' WHERE event_name = 'transactions.dispute_settled'");
        await SettleAsync();
        await SendResultAsync(order, 50_000);
        await Server.Services.GetRequiredService<OutboxDispatcher<CashBridge.Devices.DevicesDbContext>>().DispatchBatchAsync(CancellationToken);
        await Server.Services.GetRequiredService<OutboxDispatcher<TransactionsDbContext>>().DispatchBatchAsync(CancellationToken);

        await ExecuteAsync("""
            UPDATE transactions.outbox_messages SET status = 'Pending', next_attempt_at = next_attempt_at - interval '1 hour'
            WHERE status <> 'Processed'
            """);
        await SettleAsync();

        var closed = (await ListAsync(closed: true)).ShouldHaveSingleItem();
        closed.GetProperty("id").GetGuid().ShouldBe(first.GetProperty("id").GetGuid());
        var late = await OnlyCaseAsync();
        late.GetProperty("reason").GetString().ShouldBe("LateResult");
        late.GetProperty("status").GetString().ShouldBe("Open");
    }

    [Fact]
    public async Task Settlement_heardAfterANewerDispute_closesNothing()
    {
        var order = await ClaimedAsync("hold-1");
        for (var deadline = 0; deadline < 2; deadline++)
        {
            await QueryAsync(context => context.Withdrawals.Where(w => w.Id == order.TransactionId)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow()), CancellationToken));
            await Server.Services.GetRequiredService<WithdrawalDeadlines>().RunDueAsync(CancellationToken);
        }

        await SendResultAsync(order, 50_000);
        await Server.Services.GetRequiredService<OutboxDispatcher<CashBridge.Devices.DevicesDbContext>>().DispatchBatchAsync(CancellationToken);
        await ExecuteAsync("UPDATE transactions.outbox_messages SET status = 'Dead' WHERE status = 'Pending'");
        await SettleAsync();
        (await ListAsync(closed: false)).ShouldBeEmpty();
        await ResultAsync(order, 30_000, HttpStatusCode.Conflict);

        await ExecuteAsync("UPDATE transactions.outbox_messages SET status = 'Pending' WHERE status = 'Dead'");
        await SettleAsync();

        var opened = await OnlyCaseAsync();
        opened.GetProperty("status").GetString().ShouldBe("Open");
        opened.GetProperty("evidence").EnumerateArray().Select(entry => entry.GetProperty("reason").GetString())
            .ShouldBe(["ContradictoryResult"]);
    }

    [Fact]
    public async Task Decision_deliveredTwice_movesTheFundsOnce()
    {
        var order = await SilentAsync();
        await DecideAsync("NothingDispensed", null);
        await ExecuteAsync("UPDATE reconciliation.outbox_messages SET status = 'Pending'; DELETE FROM reconciliation.inbox_messages");

        await SettleAsync();

        BankServer.Movements.ShouldBe(["release hold-1"]);
        (await TransactionAsync(order)).ShouldBe("Reversed");
        (await ListAsync(closed: false)).ShouldBeEmpty();
    }

    /// <summary>Whoever approves must have seen everything, also what has not reached the case yet.</summary>
    [Fact]
    public async Task Proposal_beforeNewEvidence_isOutdated()
    {
        var order = await SilentAsync();
        var opened = await OnlyCaseAsync();
        var proposed = (await ProposeAsync(opened, "NothingDispensed", null)).Body;
        await SendResultAsync(order, 50_001);
        await Server.Services.GetRequiredService<OutboxDispatcher<CashBridge.Devices.DevicesDbContext>>().DispatchBatchAsync(CancellationToken);

        CodeOf(await StepAsync("oskar", proposed, "approve")).ShouldBe("case_changed");
        await SettleAsync();

        var changed = await OnlyCaseAsync();
        changed.GetProperty("id").GetGuid().ShouldBe(opened.GetProperty("id").GetGuid());
        changed.GetProperty("status").GetString().ShouldBe("Open");
        changed.GetProperty("evidence").EnumerateArray().Select(entry => entry.GetProperty("reason").GetString())
            .ShouldBe(["ReportMissing", "ImpossibleResult"]);
        changed.GetProperty("platform").GetProperty("dispensed").GetProperty("minorUnits").GetInt64().ShouldBe(50_001);
        CodeOf(await StepAsync("oskar", proposed, "approve")).ShouldBe("case_changed");
    }

    [Fact]
    public async Task Proposal_replacedByAnother_cannotBeApprovedUnseen()
    {
        await SilentAsync();
        var seen = (await ProposeAsync(await OnlyCaseAsync(), "CashDispensed", 50_000)).Body;
        var free = (await StepAsync("olga", seen, "take-back")).Body;
        (await ProposeAsync(free, "NothingDispensed", null)).Status.ShouldBe(HttpStatusCode.OK);

        CodeOf(await StepAsync("oskar", seen, "approve")).ShouldBe("case_changed");
        await SettleAsync();

        (await OnlyCaseAsync()).GetProperty("status").GetString().ShouldBe("Proposed");
        BankServer.Movements.ShouldBeEmpty();
    }

    // S-12
    [Fact]
    public async Task Contradiction_afterTheEnd_opensOneCaseAndMovesNothing()
    {
        var order = await ClaimedAsync("hold-1");
        await ResultAsync(order, 50_000);
        (await TransactionAsync(order)).ShouldBe("Completed");

        foreach (var amount in new[] { 0, 20_000, 30_000 })
        {
            await ResultAsync(order, amount, HttpStatusCode.Conflict);
        }

        (await TransactionAsync(order)).ShouldBe("Completed");
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
        var opened = await OnlyCaseAsync();
        opened.GetProperty("reason").GetString().ShouldBe("ContradictoryResult");
        opened.GetProperty("evidence").GetArrayLength().ShouldBe(3);
        opened.GetProperty("bank").GetProperty("captured").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
    }

    [Fact]
    public async Task Notes_takenBackByTheDevice_waitForPerson()
    {
        var order = await ClaimedAsync("hold-1");
        var entry = Entry(order, 50_000);
        entry["retracted"] = new System.Text.Json.Nodes.JsonObject { ["minorUnits"] = 20_000, ["currency"] = "PLN" };
        using (var response = await ReportAsync(order.CommandId, entry))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        await SettleAsync();

        (await TransactionAsync(order)).ShouldBe("ReconciliationRequired");
        BankServer.Requests.ShouldBeEmpty();
        var platform = (await OnlyCaseAsync()).GetProperty("platform");
        platform.GetProperty("dispensed").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
        platform.GetProperty("retracted").GetProperty("minorUnits").GetInt64().ShouldBe(20_000);
        await DecideAsync("CashDispensed", 30_000);
        BankServer.Movements.ShouldBe(["capture hold-1 30000 PLN"]);
    }

    // S-19
    [Theory]
    [InlineData(50_000, "hold_expired", "CaptureRejected")]
    [InlineData(0, "hold_captured", "ReleaseRejected")]
    public async Task Refusal_ofTheBank_opensCaseAndNewDecisionIsNewOperation(long dispensed, string code, string reason)
    {
        var order = await ClaimedAsync("hold-1");
        BankServer.Refusal = code;
        await ResultAsync(order, dispensed);
        var opened = await OnlyCaseAsync();
        opened.GetProperty("reason").GetString().ShouldBe(reason);
        opened.GetProperty("bank").GetProperty("refusal").GetString().ShouldBe(code);
        opened.GetProperty("bank").GetProperty("held").ValueKind.ShouldBe(JsonValueKind.Null);

        await DecideAsync("CashDispensed", 50_000);
        var again = await OnlyCaseAsync();
        again.GetProperty("reason").GetString().ShouldBe("CaptureRejected");
        again.GetProperty("id").GetGuid().ShouldNotBe(opened.GetProperty("id").GetGuid());

        BankServer.Refusal = null;
        await DecideAsync("CashDispensed", 50_000);
        BankServer.Movements.ShouldBe(["capture hold-1 50000 PLN"]);
        (await TransactionAsync(order)).ShouldBe("Completed");
    }

    // S-06
    [Fact]
    public async Task Journal_broken_isEvidenceInOpenCases()
    {
        await SilentAsync();
        var opened = await OnlyCaseAsync();
        opened.GetProperty("journal").GetProperty("isIntact").GetBoolean().ShouldBeTrue();
        // An old copy of the journal looks exactly like this, so it must not look like a proof that no cash came out.
        opened.GetProperty("platform").GetProperty("isClaimed").GetBoolean().ShouldBeTrue();
        opened.GetProperty("journal").GetProperty("isTraceMissing").GetBoolean().ShouldBeTrue();
        var proposed = (await ProposeAsync(opened, "NothingDispensed", null)).Body;

        var entry = JsonSerializer.SerializeToUtf8Bytes(new { type = "JournalBroken", deviceId = Device, brokenFrom = 3 });
        var broken = new { entry, signature = Key.SignData(entry, HashAlgorithmName.SHA256) };
        (await SendAsync(HttpMethod.Post, "/v1/device/journal", new { entries = Array.Empty<object>(), broken }, Token)).Dispose();
        await SettleAsync();

        CodeOf(await StepAsync("oskar", proposed, "approve")).ShouldBe("case_changed");
        var changed = await OnlyCaseAsync();
        changed.GetProperty("journal").GetProperty("isIntact").GetBoolean().ShouldBeFalse();
        var evidence = changed.GetProperty("evidence")[1];
        evidence.GetProperty("reason").GetString().ShouldBe("JournalBroken");
        evidence.GetProperty("detail").GetString().ShouldBe("reported_by_device 3");
    }

    // S-21
    [Fact]
    public async Task Result_ofCommandNobodyTook_opensCase()
    {
        var order = await OrderedAsync("hold-1");
        await ResultAsync(order, 50_000, HttpStatusCode.Conflict);
        await SettleAsync();

        // The device must not get the command any more, or it could pay out a second time while a person decides.
        using var claim = await ClaimAsync(order.CommandId);
        claim.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        Api.Clock.Advance(TimeSpan.FromSeconds(30));
        await SettleAsync();

        (await TransactionAsync(order)).ShouldBe("ReconciliationRequired");
        BankServer.Movements.ShouldBeEmpty();
        var opened = await OnlyCaseAsync();
        opened.GetProperty("reason").GetString().ShouldBe("ContradictoryResult");
        opened.GetProperty("bank").GetProperty("held").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
        opened.GetProperty("platform").GetProperty("isClaimed").GetBoolean().ShouldBeFalse();
        opened.GetProperty("journal").GetProperty("isTraceMissing").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Command_takenRightAfterAResultWithoutClaim_isShownAsClaimed()
    {
        var order = await OrderedAsync("hold-1");
        await SendResultAsync(order, 50_000);
        using var claim = await ClaimAsync(order.CommandId);
        claim.StatusCode.ShouldBe(HttpStatusCode.OK);

        await SettleAsync();

        (await TransactionAsync(order)).ShouldBe("ReconciliationRequired");
        (await OnlyCaseAsync()).GetProperty("platform").GetProperty("isClaimed").GetBoolean().ShouldBeTrue();
        BankServer.Movements.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("CashDispensed", null, Why, "invalid_decision")]
    [InlineData("CashDispensed", 0L, Why, "invalid_decision")]
    [InlineData("CashDispensed", -1L, Why, "invalid_decision")]
    [InlineData("CashDispensed", 50_001L, Why, "invalid_decision")]
    [InlineData("NothingDispensed", 1L, Why, "invalid_decision")]
    [InlineData("SettledOutside", 1L, Why, "invalid_decision")]
    [InlineData("Refund", null, Why, "invalid_request")]
    [InlineData("NothingDispensed", null, "  too short  ", "invalid_justification")]
    [InlineData("NothingDispensed", null, "With a zero \0 character.", "invalid_justification")]
    public async Task Proposal_withMistake_isRefused(string decision, long? dispensed, string justification, string code)
    {
        await SilentAsync();

        var refused = await ProposeAsync(await OnlyCaseAsync(), decision, dispensed, justification: justification);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest);
        CodeOf(refused).ShouldBe(code);
    }

    [Fact]
    public async Task Cases_areReadByTheStaffAndDecidedOnlyByOperations()
    {
        await SilentAsync();
        var opened = await OnlyCaseAsync();
        var path = $"{Cases}/{opened.GetProperty("id").GetGuid()}";
        foreach (var token in new[] { BankToken, Token })
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, token);
            response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        foreach (var user in new[] { "adam", TestIdentity.AdminName })
        {
            using var response = await SendAsync(HttpMethod.Get, path, null, await StaffAsync(user));
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            foreach (var step in new[] { "propose", "take-back", "reject", "approve" })
            {
                (await StepAsync(user, opened, step)).Status.ShouldBe(HttpStatusCode.Forbidden, $"{user} {step}");
            }
        }

        (await SendJsonAsync(HttpMethod.Post, $"{Cases}/{Guid.NewGuid()}/approve", new { version = "1.1" }, await StaffAsync("olga"), RequestKey()))
            .Status.ShouldBe(HttpStatusCode.NotFound);
        (await SendJsonAsync(HttpMethod.Post, $"{path}/approve", new { version = "1.1" }, await StaffAsync("olga"), null))
            .Status.ShouldBe(HttpStatusCode.BadRequest);
        (await SendJsonAsync(HttpMethod.Get, $"{Cases}?pageSize=101", null, await StaffAsync("olga"), null)).Status.ShouldBe(HttpStatusCode.BadRequest);
    }

    /// <summary>The settlement may overtake the dispute that it settles.</summary>
    [Fact]
    public async Task Dispute_heardAfterItsSettlement_opensNothing()
    {
        await SilentAsync();
        await DecideAsync("NothingDispensed", null);
        await ExecuteAsync("""
            DELETE FROM reconciliation.inbox_messages;
            UPDATE transactions.outbox_messages SET status = 'Pending' WHERE event_name = 'transactions.withdrawal_disputed'
            """);

        await SettleAsync();

        (await ListAsync(closed: false)).ShouldBeEmpty();
    }

    /// <summary>A device took the command over and has been silent since.</summary>
    private async Task<DispenseOrder> SilentAsync(string hold = "hold-1")
    {
        var order = await ClaimedAsync(hold);
        for (var deadline = 0; deadline < 2; deadline++)
        {
            // Moving the clock would end all tokens.
            await QueryAsync(context => context.Withdrawals.Where(w => w.Id == order.TransactionId)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.DeadlineAt, Api.Clock.GetUtcNow()), CancellationToken));
            await SettleAsync();
        }

        return order;
    }

    private async Task<DispenseOrder> ClaimedAsync(string hold)
    {
        var order = await OrderedAsync(hold);
        using var response = await ClaimAsync(order.CommandId, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();

        return order;
    }

    private async Task<DispenseOrder> OrderedAsync(string hold)
    {
        var opened = await SendJsonAsync(
            HttpMethod.Post, "/v1/device/sessions", new { operationType = "Withdrawal", amount = Amount }, Token, RequestKey());
        var id = IdOf((await ClaimAsync(opened.Body.GetProperty("qrContent").GetString()![ApiFactory.QrPrefix.Length..])).Body);
        (await StepAsync(id, "authorize", new { holdReference = hold, amount = Amount })).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
        var saved = await QueryAsync(context => context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == new TransactionId(id), CancellationToken));

        return new DispenseOrder(saved.CommandId!.Value, saved.Id, saved.DeviceId, saved.Amount, saved.ClaimDeadline!.Value);
    }

    private async Task ResultAsync(DispenseOrder order, long dispensed, HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        (await SendResultAsync(order, dispensed)).ShouldBe(expected);
        await SettleAsync();
    }

    private async Task<HttpStatusCode> SendResultAsync(DispenseOrder order, long dispensed)
    {
        using var response = await ReportAsync(order.CommandId, Entry(order, dispensed), token: Token);

        return response.StatusCode;
    }

    private Task<string> TransactionAsync(DispenseOrder order) => QueryAsync(async context =>
        (await context.Withdrawals.AsNoTracking().SingleAsync(w => w.Id == order.TransactionId, CancellationToken)).Status.ToString());

    /// <summary>Olga proposes and Oskar approves.</summary>
    private async Task DecideAsync(string decision, long? dispensed)
    {
        var proposed = await ProposeAsync(await OnlyCaseAsync(), decision, dispensed);
        proposed.Status.ShouldBe(HttpStatusCode.OK);
        (await StepAsync("oskar", proposed.Body, "approve")).Status.ShouldBe(HttpStatusCode.OK);
        await SettleAsync();
    }

    private async Task<ApiAnswer> ProposeAsync(
        JsonElement found, string decision, long? dispensed, string who = "olga", string justification = Why) => await SendJsonAsync(
        HttpMethod.Post,
        $"{Cases}/{found.GetProperty("id").GetGuid()}/propose",
        new
        {
            version = found.GetProperty("version").GetString(),
            decision,
            dispensed = dispensed is null ? null : new { minorUnits = dispensed, currency = "PLN" },
            justification,
        },
        await StaffAsync(who),
        RequestKey());

    private async Task<ApiAnswer> StepAsync(string who, JsonElement found, string step) => await SendJsonAsync(
        HttpMethod.Post,
        $"{Cases}/{found.GetProperty("id").GetGuid()}/{step}",
        new { version = found.GetProperty("version").GetString(), reason = "I do not agree with it.", decision = "SettledOutside", justification = Why },
        await StaffAsync(who),
        RequestKey());

    private async Task<JsonElement> OnlyCaseAsync() =>
        await ReadAsync((await ListAsync(closed: false)).ShouldHaveSingleItem().GetProperty("id").GetGuid());

    private async Task<JsonElement> ReadAsync(Guid id)
    {
        var answer = await SendJsonAsync(HttpMethod.Get, $"{Cases}/{id}", null, await StaffAsync("olga"), null);
        answer.Status.ShouldBe(HttpStatusCode.OK);

        return answer.Body;
    }

    private async Task<List<JsonElement>> ListAsync(bool closed)
    {
        var answer = await SendJsonAsync(HttpMethod.Get, $"{Cases}?closed={(closed ? "true" : "false")}", null, await StaffAsync("olga"), null);
        answer.Status.ShouldBe(HttpStatusCode.OK);

        return [.. answer.Body.GetProperty("items").EnumerateArray()];
    }

    private async Task<string> StaffAsync(string user) => _staff.TryGetValue(user, out var token)
        ? token
        : _staff[user] = await StaffTokenAsync(user, TestIdentity.AdminPassword);

    private async Task<string> FailureOfAsync(string sql) =>
        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(sql))).MessageText;

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = await Postgres.OpenConnectionAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}
