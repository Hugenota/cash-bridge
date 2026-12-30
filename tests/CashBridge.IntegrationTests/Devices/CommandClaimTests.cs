using System.Net;
using CashBridge.Devices.Contracts;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.SharedKernel;

namespace CashBridge.IntegrationTests.Devices;

/// <summary>A command is taken over at most once, and never after it was taken back.</summary>
public sealed class CommandClaimTests(PostgresFixture postgres) : CommandTest(postgres)
{
    [Fact]
    public async Task Command_ordered_isPendingUntilClaimed()
    {
        var order = await OrderAsync();
        (await PendingAsync()).ShouldBe([order.CommandId]);

        using var response = await ClaimAsync(order.CommandId);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var command = await JsonAsync(response);
        command.GetProperty("commandId").GetGuid().ShouldBe(order.CommandId);
        command.GetProperty("transactionId").GetGuid().ShouldBe(order.TransactionId.Value);
        command.GetProperty("amount").GetProperty("minorUnits").GetInt64().ShouldBe(50_000);
        command.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("PLN");
        (await PendingAsync()).ShouldBeEmpty();
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed"]);
    }

    [Fact]
    public async Task Order_repeated_changesNothing()
    {
        var order = await OrderAsync();
        await CommandsAsync(commands => commands.OrderAsync(order with { ClaimDeadline = order.ClaimDeadline.AddHours(1) }, CancellationToken));
        (await PendingAsync()).ShouldBe([order.CommandId]);
        (await ClaimAsync(order.CommandId)).Dispose();

        await CommandsAsync(commands => commands.OrderAsync(order, CancellationToken));

        (await PendingAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task CommandId_usedForAnotherPayment_isMistakeOfTheCaller()
    {
        var order = await OrderAsync();

        await Should.ThrowAsync<InvalidOperationException>(() => CommandsAsync(commands =>
            commands.OrderAsync(order with { Amount = new Money(1, Currency.PLN) }, CancellationToken)));
        await Should.ThrowAsync<InvalidOperationException>(() => WithdrawAsync(order with { TransactionId = TransactionId.New() }));
    }

    [Fact]
    public async Task Claim_repeatedAfterLostAnswer_returnsTheSameCommand()
    {
        var order = await ClaimedOrderAsync();
        Api.Clock.Advance(TimeSpan.FromMinutes(1));

        using var repeated = await ClaimAsync(order.CommandId);

        repeated.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await JsonAsync(repeated)).GetProperty("commandId").GetGuid().ShouldBe(order.CommandId);
        (await EventsAsync(order)).Count.ShouldBe(1);
    }

    /// <summary>A device that lost its journal must not hear that it may pay out.</summary>
    [Theory]
    [InlineData("attempt-1")]
    [InlineData("another")]
    public async Task Claim_repeatedAfterTheResult_isRefused(string key)
    {
        var order = await ClaimedOrderAsync();
        (await ReportAsync(order)).EnsureSuccessStatusCode().Dispose();

        using var repeated = await ClaimAsync(order.CommandId, key: key);

        await ShouldBeRefusedAsync(repeated, HttpStatusCode.Conflict, "command_already_reported");
        (await WithdrawAsync(order)).ShouldBe(WithdrawalAnswer.AlreadyClaimed);
        (await EventsAsync(order)).Count.ShouldBe(2);
    }

    /// <summary>A person has decided that nothing came out, so the money goes back to the customer.</summary>
    [Fact]
    public async Task Claim_repeatedAfterTheCommandWasClosed_isRefused()
    {
        var order = await ClaimedOrderAsync();
        (await CloseAsync(order.CommandId)).ShouldBe(CloseAnswer.Closed);
        (await CloseAsync(order.CommandId)).ShouldBe(CloseAnswer.Closed);

        await ShouldBeRefusedAsync(await ClaimAsync(order.CommandId), HttpStatusCode.Conflict, "command_expired");

        // A result that comes later is still a proof.
        (await ReportAsync(order)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", "devices.dispense_reported 50000"]);
        (await CloseAsync(order.CommandId)).ShouldBe(CloseAnswer.AlreadyReported);
    }

    [Fact]
    public async Task UnknownCommand_closed_isMistakeOfTheCaller() =>
        await Should.ThrowAsync<InvalidOperationException>(() => CloseAsync(Guid.CreateVersion7()));

    /// <summary>The answer has to be true at the moment when money moves, whichever of the two came first.</summary>
    [Fact]
    public async Task Command_closedAndReportedAtOnce_neverHidesTheResult()
    {
        for (var i = 0; i < 10; i++)
        {
            var order = await ClaimedOrderAsync();

            var close = CloseAsync(order.CommandId);
            using var report = await ReportAsync(order);
            var answer = await close;

            report.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", "devices.dispense_reported 50000"]);
            (await CloseAsync(order.CommandId)).ShouldBe(CloseAnswer.AlreadyReported);
            answer.ShouldBeOneOf(CloseAnswer.Closed, CloseAnswer.AlreadyReported);
            await ShouldBeRefusedAsync(await ClaimAsync(order.CommandId), HttpStatusCode.Conflict, "command_already_reported");
        }
    }

    [Fact]
    public async Task Command_closedAndClaimedAgainAtOnce_isRefusedAfterTheAnswer()
    {
        var order = await ClaimedOrderAsync();
        var claims = Enumerable.Range(0, 5).Select(_ => ClaimAsync(order.CommandId)).ToList();

        (await CloseAsync(order.CommandId)).ShouldBe(CloseAnswer.Closed);
        await ShouldBeRefusedAsync(await ClaimAsync(order.CommandId), HttpStatusCode.Conflict, "command_expired");

        foreach (var response in await Task.WhenAll(claims))
        {
            // Repeated before the end of the command or after it, but never anything else.
            response.StatusCode.ShouldBeOneOf(HttpStatusCode.OK, HttpStatusCode.Conflict);
            response.Dispose();
        }
    }

    [Fact]
    public async Task Command_claimedByManyAttemptsAtOnce_isTakenOverOnce()
    {
        var order = await OrderAsync();

        var statuses = await Task.WhenAll(Enumerable.Range(0, 20).Select(async attempt =>
        {
            using var response = await ClaimAsync(order.CommandId, key: $"attempt-{attempt}");

            return response.StatusCode;
        }));

        statuses.Count(status => status == HttpStatusCode.OK).ShouldBe(1);
        statuses.Count(status => status == HttpStatusCode.Conflict).ShouldBe(19);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed"]);
        using var late = await ClaimAsync(order.CommandId, key: "another");
        await ShouldBeRefusedAsync(late, HttpStatusCode.Conflict, "command_already_claimed");
    }

    [Theory]
    [InlineData(null, "idempotency_key_required")]
    [InlineData("", "idempotency_key_required")]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", "idempotency_key_invalid")]
    public async Task ClaimWithoutUsableKey_sent_isRefused(string? key, string code)
    {
        var order = await OrderAsync();

        using var response = await ClaimAsync(order.CommandId, key: key);

        await ShouldBeRefusedAsync(response, HttpStatusCode.BadRequest, code);
        (await PendingAsync()).ShouldBe([order.CommandId]);
    }

    [Theory]
    [InlineData(29, HttpStatusCode.OK)]
    [InlineData(30, HttpStatusCode.Conflict)]
    public async Task Command_claimedLate_respectsTheDeadlineOfTheServer(int seconds, HttpStatusCode status)
    {
        var order = await OrderAsync();
        Api.Clock.Advance(TimeSpan.FromSeconds(seconds));

        (await PendingAsync()).Count.ShouldBe(status == HttpStatusCode.OK ? 1 : 0);
        using var response = await ClaimAsync(order.CommandId);

        response.StatusCode.ShouldBe(status);
    }

    [Fact]
    public async Task CommandOfAnotherDevice_isInvisibleEverywhere()
    {
        using var otherKey = NewKey();
        var other = await RegisteredDeviceAsync(otherKey);
        var otherToken = await DeviceTokenAsync(other, otherKey);
        var order = await OrderAsync();

        (await PendingAsync(otherToken)).ShouldBeEmpty();
        using (var claim = await ClaimAsync(order.CommandId, otherToken))
        {
            await ShouldBeRefusedAsync(claim, HttpStatusCode.NotFound, "command_not_found");
        }

        (await ClaimAsync(order.CommandId)).Dispose();
        using var result = await ReportAsync(
            order.CommandId, Entry(order with { DeviceId = new DeviceId(other) }), otherKey, otherToken);
        await ShouldBeRefusedAsync(result, HttpStatusCode.NotFound, "command_not_found");
        (await ProofsAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Command_withdrawn_cannotBeClaimed()
    {
        var order = await OrderAsync();

        (await WithdrawAsync(order)).ShouldBe(WithdrawalAnswer.Withdrawn);
        (await WithdrawAsync(order)).ShouldBe(WithdrawalAnswer.Withdrawn);

        (await PendingAsync()).ShouldBeEmpty();
        using var response = await ClaimAsync(order.CommandId);
        await ShouldBeRefusedAsync(response, HttpStatusCode.Conflict, "command_expired");
        (await EventsAsync(order)).ShouldBe(["devices.dispense_withdrawn"]);
    }

    [Fact]
    public async Task Command_withdrawnBeforeItWasOrdered_neverBecomesAvailable()
    {
        var order = NewOrder();

        (await WithdrawAsync(order)).ShouldBe(WithdrawalAnswer.Withdrawn);
        await CommandsAsync(commands => commands.OrderAsync(order, CancellationToken));

        (await PendingAsync()).ShouldBeEmpty();
        using var response = await ClaimAsync(order.CommandId);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Command_withdrawnAfterClaim_staysClaimed()
    {
        var order = await ClaimedOrderAsync();
        (await WithdrawAsync(order)).ShouldBe(WithdrawalAnswer.AlreadyClaimed);

        (await ReportAsync(order)).Dispose();

        (await WithdrawAsync(order)).ShouldBe(WithdrawalAnswer.AlreadyClaimed);
        (await EventsAsync(order)).ShouldBe(["devices.dispense_claimed", "devices.dispense_reported 50000"]);
    }

    /// <summary>The most dangerous race of the platform (DEV-6): both sides must agree on who won.</summary>
    [Fact]
    public async Task ClaimAndWithdrawal_atTheSameTime_haveOneWinner()
    {
        var winners = new List<bool>();
        for (var round = 0; round < 25; round++)
        {
            var order = await OrderAsync();
            var claim = Task.Run(() => ClaimAsync(order.CommandId), CancellationToken);
            var withdrawal = Task.Run(() => WithdrawAsync(order), CancellationToken);

            using var response = await claim;
            var claimed = response.StatusCode == HttpStatusCode.OK;

            (await withdrawal).ShouldBe(claimed ? WithdrawalAnswer.AlreadyClaimed : WithdrawalAnswer.Withdrawn);
            (await EventsAsync(order)).ShouldBe([claimed ? "devices.dispense_claimed" : "devices.dispense_withdrawn"]);
            winners.Add(claimed);
        }
    }

    [Fact]
    public async Task SuspendedDevice_claims_isForbiddenButReportsWhatItStarted()
    {
        var started = await ClaimedOrderAsync();
        var waiting = await OrderAsync();
        await AdminDoesAsync(Device, "suspend");

        using var claim = await ClaimAsync(waiting.CommandId);
        using var result = await ReportAsync(started);

        claim.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        result.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await EventsAsync(waiting)).ShouldBeEmpty();
    }

    private Task<CloseAnswer> CloseAsync(Guid command) =>
        CommandsAsync(commands => commands.CloseAsync(command, CancellationToken));
}
