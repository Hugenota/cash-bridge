using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Sessions.Contracts;
using CashBridge.SharedKernel;
using CashBridge.Transactions;
using CashBridge.Transactions.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CashBridge.IntegrationTests.Transactions;

public sealed class DeviceSessionsTests(PostgresFixture postgres) : WithdrawalTest(postgres)
{
    private static readonly DeviceId Device = DeviceId.New();

    [Theory]
    [InlineData("claim", true)]
    [InlineData("claim, authorize", true)]
    [InlineData("claim, authorize, start", true)]
    [InlineData("claim, authorize, start, dispense", false)]
    [InlineData("claim, authorize, start, dispense nothing", false)]
    [InlineData("claim, decline", false)]
    [InlineData("claim, wait", false)]
    [InlineData("claim, authorize, wait", true)]
    [InlineData("wait", false)]
    [InlineData("", false)]
    public async Task NewSession_afterEarlierSteps_opensOnlyWhenNoCashCanCome(string steps, bool busy)
    {
        await PlayAsync(steps);

        var result = await OpenAsync(Device);

        (result.IsSuccess ? null : result.Error.Code).ShouldBe(busy ? "device_busy" : null);
        (await OpenAsync(DeviceId.New())).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ClaimWithoutWithdrawal_afterACrash_keepsTheDeviceBusy()
    {
        var session = (await OpenAsync(Device)).Value;
        await RunAsync<ClaimedSessions, Result<WithdrawalTransaction>>(
            claimed => claimed.ClaimAsync(TokenOf(session), Bank, "customer-1", "key", CancellationToken), commit: false);
        (await QueryAsync(context => context.Withdrawals.CountAsync(CancellationToken))).ShouldBe(0);

        (await OpenAsync(Device)).Error.Code.ShouldBe("device_busy");
        (await FindAsync(session.SessionId)).Value.Status.ShouldBe(DeviceSessionStatus.WaitingForConsent);
    }

    [Fact]
    public async Task ParallelClaimAndNewSession_onOneDevice_neverBothSucceed()
    {
        for (var round = 0; round < 10; round++)
        {
            var device = DeviceId.New();
            var first = (await OpenAsync(device)).Value;

            var claim = ClaimAsync(first);
            var second = OpenAsync(device);
            await Task.WhenAll(claim, second);

            ((await claim).IsSuccess && (await second).IsSuccess).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("", "WaitingForScan", 120)]
    [InlineData("wait", "Ended", null)]
    [InlineData("claim", "WaitingForConsent", 120)]
    [InlineData("claim, wait", "Ended", null)]
    [InlineData("claim, decline", "Ended", null)]
    [InlineData("claim, authorize", "Authorized", null)]
    [InlineData("claim, authorize, wait", "Authorized", null)]
    [InlineData("claim, authorize, start, dispense", "Authorized", null)]
    [InlineData("claim, authorize, start, dispense nothing", "Ended", null)]
    public async Task Session_readByItsDevice_showsWhatTheScreenNeeds(string steps, string expected, int? expiresIn)
    {
        var start = Now;
        var session = await PlayAsync(steps);

        var view = (await FindAsync(session)).Value;

        view.ShouldBe(new DeviceSessionView(session, Enum.Parse<DeviceSessionStatus>(expected), expiresIn is null ? null : start.AddSeconds(expiresIn.Value)));
    }

    [Fact]
    public async Task ReplacedSession_read_hasEnded()
    {
        var first = await PlayAsync("");
        await OpenAsync(Device);

        (await FindAsync(first)).Value.Status.ShouldBe(DeviceSessionStatus.Ended);
    }

    [Fact]
    public async Task ForeignSession_usedByAnotherDevice_looksMissingAndStaysOpen()
    {
        var session = (await OpenAsync(Device)).Value;
        var other = DeviceId.New();

        (await FindAsync(session.SessionId, other)).Error.Code.ShouldBe("session_not_found");
        (await CancelAsync(session.SessionId, other)).Error.Code.ShouldBe("session_not_found");
        (await FindAsync(SessionId.New())).Error.Code.ShouldBe("session_not_found");
        (await ClaimAsync(session)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("wait")]
    [InlineData("claim")]
    [InlineData("claim, decline")]
    public async Task Cancel_beforeConsent_endsTheSessionAndFreesTheDevice(string steps)
    {
        var session = await PlayAsync(steps);

        (await CancelAsync(session)).Value.Status.ShouldBe(DeviceSessionStatus.Ended);
        (await CancelAsync(session)).Value.Status.ShouldBe(DeviceSessionStatus.Ended);

        (await FindAsync(session)).Value.Status.ShouldBe(DeviceSessionStatus.Ended);
        (await OpenAsync(Device)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Cancel_ofOpenSession_disablesTheCode()
    {
        var session = (await OpenAsync(Device)).Value;

        await CancelAsync(session.SessionId);

        (await ClaimAsync(session)).Error.Code.ShouldBe("session_expired");
    }

    [Fact]
    public async Task Cancel_whileDispensing_isRefused()
    {
        var session = await PlayAsync("claim, authorize, start");

        (await CancelAsync(session)).Error.Code.ShouldBe("invalid_transition");
    }

    [Fact]
    public async Task ParallelCancelAndAuthorize_haveOneWinner()
    {
        for (var round = 0; round < 10; round++)
        {
            var session = (await OpenAsync(DeviceId.New())).Value;
            var withdrawal = (await ClaimAsync(session)).Value;
            var authorized = false;

            var cancel = CancelAsync(session.SessionId, withdrawal.DeviceId);
            await Task.WhenAll(cancel, ChangeAsync(withdrawal.Id, w => authorized = w.Authorize("hold-1", Amount, "bank", Now).IsSuccess));

            (await cancel).IsSuccess.ShouldBe(!authorized);
            (await LoadAsync(withdrawal.Id)).Status.ShouldBe(authorized ? WithdrawalStatus.Authorized : WithdrawalStatus.Cancelled);
        }
    }

    private static string TokenOf(OpenedSession session) => session.QrContent[ApiFactory.QrPrefix.Length..];

    private Task<Result<OpenedSession>> OpenAsync(DeviceId device) => RunAsync<DeviceSessions, Result<OpenedSession>>(
        sessions => sessions.OpenAsync(device, OperationType.Withdrawal, Amount, CancellationToken));

    private Task<Result<DeviceSessionView>> FindAsync(SessionId session, DeviceId? device = null) =>
        RunAsync<DeviceSessions, Result<DeviceSessionView>>(sessions => sessions.FindAsync(device ?? Device, session, CancellationToken));

    private Task<Result<DeviceSessionView>> CancelAsync(SessionId session, DeviceId? device = null) =>
        RunAsync<DeviceSessions, Result<DeviceSessionView>>(
            sessions => sessions.CancelAsync(device ?? Device, session, "device", CancellationToken));

    private Task<Result<WithdrawalTransaction>> ClaimAsync(OpenedSession session) =>
        RunAsync<ClaimedSessions, Result<WithdrawalTransaction>>(claimed => claimed.ClaimAsync(
            TokenOf(session), Bank, "customer-1", "7d1f0a52-0c55-4a53-9d1c-000000000001", CancellationToken));

    /// <summary>Opens a session on the device and performs the listed steps.</summary>
    private async Task<SessionId> PlayAsync(string steps)
    {
        var session = (await OpenAsync(Device)).Value;
        TransactionId id = default;
        foreach (var step in steps.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            switch (step)
            {
                case "claim":
                    id = (await ClaimAsync(session)).Value.Id;
                    break;
                case "wait":
                    Api.Clock.Advance(TimeSpan.FromSeconds(120));
                    break;
                default:
                    await ChangeAsync(id, w => _ = step switch
                    {
                        "authorize" => w.Authorize("hold-1", Amount, "bank", Now),
                        "decline" => w.Decline("bank", Now),
                        "start" => w.StartDispensing("device", Now),
                        "dispense" => w.ReportDispense(Amount, "device", Now),
                        "dispense nothing" => w.ReportDispense(new Money(0, Currency.PLN), "device", Now),
                        _ => throw new ArgumentException(step),
                    });
                    break;
            }
        }

        return session.SessionId;
    }

    private async Task<TResult> RunAsync<TService, TResult>(Func<TService, Task<TResult>> action, bool commit = true)
        where TService : notnull
    {
        await using var scope = Services.CreateAsyncScope();
        await using var transaction = await scope.ServiceProvider.GetRequiredService<TransactionsDbContext>()
            .Database.BeginTransactionAsync(CancellationToken);
        var result = await action(scope.ServiceProvider.GetRequiredService<TService>());
        if (commit)
        {
            await transaction.CommitAsync(CancellationToken);
        }

        return result;
    }
}
