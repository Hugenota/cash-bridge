extern alias DeviceSimulator;

using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Cash;
using DeviceSimulator::CashBridge.Simulators.Device.Engine;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests.DeviceSimulator;

public sealed class AtmWithdrawalTests(PostgresFixture postgres) : AtmTest(postgres)
{
    [Fact]
    public async Task Withdrawal_fromTheFirstStartToTheCash_isRecordedOnBothSides()
    {
        await StartAsync(withCode: true);
        (View.Screen, View.OperatorName, View.Address).ShouldBe((AtmScreen.ChooseAmount, "Operator <script>", "1 Test Street"));
        View.QuickAmounts.ShouldBe([5_000, 10_000, 20_000, 30_000, 50_000, 100_000]);

        await StartWithdrawalAsync();
        (View.Screen, View.Amount, View.QrContent, View.CanCancel).ShouldBe((AtmScreen.ScanCode, 38_000, FakeSessions.QrContent, true));
        View.ExpiresAt.ShouldBe(Api.Clock.GetUtcNow().AddSeconds(120));

        Sessions.Status = "WaitingForConsent";
        await StepAsync();
        (View.Screen, View.QrContent, View.CanCancel).ShouldBe((AtmScreen.WaitForConsent, null, true));

        var order = await AuthorizeAsync();
        await StepAsync();

        (View.Screen, View.Dispensed, View.TransactionId).ShouldBe((AtmScreen.Dispensed, 38_000, order.TransactionId.Value));
        Dispenser.PaidOut.ShouldBe(38_000);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
        View.Cassettes.ShouldBe(Dispenser.Count());
        Atm.ReadJournal(null, 10).Select(entry => entry.Type.ToString())
            .ShouldBe(["DispenseResult", "DispenseIntent", "ClaimAttempt", "CassettesLoaded"]);

        PassTime(TimeSpan.FromSeconds(20));
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        await StepAsync();
        Dispenser.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData(20_000, nameof(AtmScreen.PartlyDispensed))]
    [InlineData(0, nameof(AtmScreen.NotDispensed))]
    public async Task LessCashThanOrdered_dispensed_isReportedAsItIs(long dispensed, string screen)
    {
        Dispenser.Behaviour = notes => new Notes(notes.Where(note => note.Key == dispensed));
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();

        await StepAsync();

        (View.Screen.ToString(), View.Dispensed).ShouldBe((screen, dispensed));
        (await EventsAsync(order)).ShouldBe(["claimed", $"reported {dispensed}"]);
        View.Cassettes.ShouldBe(Dispenser.Count());
    }

    [Theory]
    [InlineData(3_000)]
    [InlineData(100_000_000)]
    [InlineData(-5_000)]
    public async Task ImpossibleAmount_chosen_opensNoSession(long amount)
    {
        await StartAsync(withCode: true);

        (await Atm.StartAsync(amount, CancellationToken)).ShouldBe(StartAnswer.NotPossible);

        Atm.Check(amount).IsPossible.ShouldBeFalse();
        Sessions.Opened.ShouldBeEmpty();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Theory]
    [InlineData("WaitingForScan", 120, nameof(AtmScreen.CodeExpired))]
    [InlineData("WaitingForScan", 10, nameof(AtmScreen.Ended))]
    [InlineData("WaitingForConsent", 120, nameof(AtmScreen.Ended))]
    public async Task Session_endedWithoutPayment_saysWhy(string before, int seconds, string screen)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        Sessions.Status = before;
        await StepAsync();
        PassTime(TimeSpan.FromSeconds(seconds));
        Sessions.Status = "Ended";

        await StepAsync();

        (View.Screen.ToString(), View.Amount).ShouldBe((screen, 38_000));
        await StartWithdrawalAsync();
        View.Screen.ShouldBe(AtmScreen.ScanCode);
        Sessions.Opened.Count.ShouldBe(2);
    }

    /// <summary>The customer may have scanned the code in the last second, so only the server ends a session.</summary>
    [Fact]
    public async Task Code_expiredOnTheClockOnly_staysOnTheScreen()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        PassTime(TimeSpan.FromMinutes(3));

        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.ScanCode);
    }

    [Fact]
    public async Task Operation_cancelled_endsAtOnce()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();

        await Atm.CancelAsync(CancellationToken);

        Sessions.Status.ShouldBe("Ended");
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Fact]
    public async Task Operation_cancelledAfterTheBankAgreed_goesOn()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        await AuthorizeAsync();

        await Atm.CancelAsync(CancellationToken);

        View.Screen.ShouldBe(AtmScreen.Dispensed);
        Dispenser.PaidOut.ShouldBe(38_000);
    }

    [Fact]
    public async Task Connection_lostDuringOperation_keepsTheScreen()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        Network.LosesRequest = "";

        await StepAsync();
        (View.Screen, View.IsReconnecting).ShouldBe((AtmScreen.ScanCode, true));
        await Atm.CancelAsync(CancellationToken);
        View.Screen.ShouldBe(AtmScreen.ScanCode);

        // The wish to cancel is not forgotten.
        Network.LosesRequest = null;
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The screen shows how much time is left, so a state without the deadline cannot be shown.</summary>
    [Theory]
    [InlineData("WaitingForScan")]
    [InlineData("WaitingForConsent")]
    public async Task Deadline_missingInTheAnswer_countsAsNoAnswer(string status)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        Sessions.Status = status;
        Sessions.HidesDeadline = true;

        await StepAsync();
        (View.Screen, View.IsReconnecting).ShouldBe((AtmScreen.ScanCode, true));
        View.ExpiresAt.ShouldNotBeNull();

        Sessions.HidesDeadline = false;
        await StepAsync();
        View.IsReconnecting.ShouldBeFalse();
        View.ExpiresAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Connection_lostWithoutOperation_takesTheDeviceOutOfService()
    {
        await StartAsync(withCode: true);
        Network.LosesRequest = "";
        PassTime(TimeSpan.FromSeconds(10));

        await StepAsync();
        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.NoConnection));

        Network.LosesRequest = null;
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Fact]
    public async Task Device_suspended_isOutOfServiceUntilActivated()
    {
        await StartAsync(withCode: true);
        await AdminDoesAsync(DeviceId, "suspend");
        PassTime(TimeSpan.FromSeconds(10));

        await StepAsync();
        View.Reason.ShouldBe(OutOfServiceReason.Suspended);

        await AdminDoesAsync(DeviceId, "activate");
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task ClockOfTheDevice_wrongByOneDay_changesNothing(int days)
    {
        await StartAsync(withCode: true, clock: new FakeTimeProvider(Api.Clock.GetUtcNow().AddDays(days)));
        // Registration was the first contact, so the time is known only now.
        await StepAsync();
        await StartWithdrawalAsync();
        View.ExpiresAt.ShouldBe(DeviceClock.GetUtcNow().AddSeconds(120));
        var order = await AuthorizeAsync();

        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.Dispensed);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
    }

    [Fact]
    public async Task Command_ordered_wakesTheDeviceThroughTheHub()
    {
        await StartAsync(withCode: true, withWorkers: true);
        await UntilAsync(() => View.Screen == AtmScreen.ChooseAmount);
        // The clock stands still, so the device does nothing on its own after its first steps.
        await UntilAsync(() => Logs.Messages.Any(message => message.StartsWith("Listening", StringComparison.Ordinal)), () => PassTime(TimeSpan.FromSeconds(1)));
        await StartWithdrawalAsync();

        await AuthorizeAsync();

        await UntilAsync(() => View.Screen == AtmScreen.Dispensed);
    }

    [Fact]
    public async Task Logs_ofWholeWithdrawal_containNoSecrets()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.Dispensed);

        var keyLine = File.ReadAllLines(Path.Combine(DataDirectory, "device.key"))[2];
        Logs.Messages.ShouldNotBeEmpty();
        Logs.Messages.ShouldAllBe(message =>
            !message.Contains("secret-token-of-the-session", StringComparison.Ordinal)
            && !message.Contains(Network.Authorization!.Parameter!, StringComparison.Ordinal)
            && !message.Contains(keyLine, StringComparison.Ordinal));
    }

    private static async Task UntilAsync(Func<bool> condition, Action? between = null)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
        {
            between?.Invoke();
            await Task.Delay(100, CancellationToken);
        }

        condition().ShouldBeTrue();
    }
}
