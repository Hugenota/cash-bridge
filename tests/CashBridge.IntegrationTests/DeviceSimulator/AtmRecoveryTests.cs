extern alias DeviceSimulator;

using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Cash;
using DeviceSimulator::CashBridge.Simulators.Device.Engine;
using Microsoft.Data.Sqlite;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>The rule of every test here: whatever breaks, the cash comes out at most once, and the report is true.</summary>
public sealed class AtmRecoveryTests(PostgresFixture postgres) : AtmTest(postgres)
{
    [Fact]
    public async Task AnswerToClaim_lost_isAskedForAgainAndTheCashComesOutOnce()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Network.LosesAnswer = "/claim";
        await StepAsync();
        (View.Screen, Dispenser.Calls).ShouldBe((AtmScreen.Dispensing, 0));

        Network.LosesAnswer = null;
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.Dispensed);
        Dispenser.PaidOut.ShouldBe(38_000);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerToClaim_afterTheDeadline_paysNothingOut(bool wasClaimed)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Lose("/claim", answerOnly: wasClaimed);
        await StepAsync();
        PassTime(TimeSpan.FromSeconds(31));
        await StepAsync();
        // The customer does not wait for ever.
        (View.Screen, View.Dispensed).ShouldBe((AtmScreen.NotDispensed, 0));
        PassTime(TimeSpan.FromSeconds(20));
        await StepAsync();
        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.NoConnection));

        LoseNothing();
        await StepAsync();
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        Dispenser.Calls.ShouldBe(0);
        (await EventsAsync(order)).ShouldBe(wasClaimed ? ["claimed", "reported 0"] : []);
    }

    /// <summary>For example after the computer was asleep.</summary>
    [Fact]
    public async Task AnswerToClaim_firstAfterTheDeadline_paysNothingOut()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Lose("/claim", answerOnly: true);
        await StepAsync();
        LoseNothing();
        PassTime(TimeSpan.FromSeconds(31));

        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.NotDispensed);
        Dispenser.Calls.ShouldBe(0);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 0"]);
    }

    /// <summary>The customer may be gone, so a claim from before the restart never pays out, even before the deadline.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Process_killedDuringClaim_reportsThatNothingCameOut(bool wasClaimed)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Lose("/claim", answerOnly: wasClaimed);
        await StepAsync();
        LoseNothing();

        await RestartAsync();
        await StepAsync();
        await StepAsync();

        Dispenser.Calls.ShouldBe(0);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 0"]);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>DEV-7. The intent is on the disk and nobody knows how much came out.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(20_000)]
    [InlineData(38_000)]
    public async Task Process_killedWhilePayingOut_neverPaysAgainAndWaitsForCounting(long reallyDispensed)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        var dispensing = new TaskCompletionSource();
        Dispenser.Behaviour = notes => reallyDispensed == notes.Total ? notes : new Notes(notes.Where(note => note.Key == reallyDispensed));
        Dispenser.Ending = () =>
        {
            dispensing.SetResult();

            return new TaskCompletionSource().Task;
        };
        _ = StepAsync();
        await dispensing.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        View.Screen.ShouldBe(AtmScreen.Dispensing);

        await RestartAsync();
        (View.Screen, View.Amount, View.Dispensed, View.TransactionId)
            .ShouldBe((AtmScreen.ResultUnknown, 38_000, null, order.TransactionId.Value));
        PassTime(TimeSpan.FromSeconds(60));
        await StepAsync();
        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.CashMustBeCounted));
        (await Atm.StartAsync(10_000, CancellationToken)).ShouldBe(StartAnswer.NotPossible);
        await RestartAsync();
        await StepAsync();

        Dispenser.Calls.ShouldBe(1);
        Dispenser.PaidOut.ShouldBe(reallyDispensed);
        (await EventsAsync(order)).ShouldBe(["claimed"]);

        (await Atm.CountCashAsync(CancellationToken)).ShouldBeTrue();
        await Atm.FinishAsync(CancellationToken);
        await StepAsync();

        (await EventsAsync(order)).ShouldBe(["claimed", $"reported {reallyDispensed}"]);
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        View.Cassettes.ShouldBe(Dispenser.Count());
        (await Atm.CountCashAsync(CancellationToken)).ShouldBeFalse();

        // The platform still shows the session as authorized, but its command is done.
        await RestartAsync();
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Fact]
    public async Task Dispenser_failedWithoutResult_isUnknownAsWell()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Dispenser.Ending = () => throw new IOException("The sensor is silent.");

        await StepAsync();
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.ResultUnknown);
        Dispenser.Calls.ShouldBe(1);
        (await EventsAsync(order)).ShouldBe(["claimed"]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Result_notDelivered_isSentAgainUntilItIs(bool arrived, bool restart)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Lose("/result", answerOnly: arrived);
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.Dispensed);

        // The next customer waits until the money of the previous one is settled.
        await Atm.FinishAsync(CancellationToken);
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.OutOfService);
        LoseNothing();
        if (restart)
        {
            await RestartAsync();
        }

        await StepAsync();
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        Dispenser.PaidOut.ShouldBe(38_000);
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
    }

    [Fact]
    public async Task Result_waitingWhileTheKeyWasRevoked_isSentWithTheNewKey()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Network.LosesRequest = "/result";
        await StepAsync();
        await AdminDoesAsync(DeviceId, "revoke-key");
        Network.LosesRequest = null;
        await StepAsync();
        (await EventsAsync(order)).ShouldBe(["claimed"]);

        (await Atm.RegisterAsync(await CreateCodeAsync(DeviceId), CancellationToken)).ShouldBeNull();
        // Connected again, but the next customer has to wait for the money of the previous one.
        await Atm.FinishAsync(CancellationToken);
        View.Reason.ShouldBe(OutOfServiceReason.Unfinished);
        await StepAsync();

        (await EventsAsync(order)).ShouldBe(["claimed", "reported 38000"]);
    }

    /// <summary>An administrator gives the code of another device. The server takes results only from the device that paid out.</summary>
    [Theory]
    [InlineData("result", 38_000)]
    [InlineData("claim", 0)]
    [InlineData("intent", 38_000)]
    public async Task CodeOfAnotherDevice_duringUnfinishedWork_isRefused(string unfinished, long reported)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        if (unfinished == "intent")
        {
            var dispensing = new TaskCompletionSource();
            Dispenser.Ending = () =>
            {
                dispensing.SetResult();

                return new TaskCompletionSource().Task;
            };
            _ = StepAsync();
            await dispensing.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken);
        }
        else
        {
            Network.LosesAnswer = unfinished == "claim" ? "/claim" : null;
            Network.LosesRequest = unfinished == "result" ? "/result" : null;
            await StepAsync();
        }

        await StopAsync();
        await StartAsync(code: await CreateCodeAsync(await CreateDeviceAsync()));

        Logs.Messages.ShouldContain(message => message.Contains("unfinished_work", StringComparison.Ordinal));
        (Network.LosesAnswer, Network.LosesRequest) = (null, null);
        await StepAsync();
        if (unfinished == "intent")
        {
            (await Atm.CountCashAsync(CancellationToken)).ShouldBeTrue();
        }

        await StepAsync();
        await StepAsync();
        (await EventsAsync(order)).ShouldBe(["claimed", $"reported {reported}"]);

        // The right code still works, although the refused one has used up a key.
        await AdminDoesAsync(DeviceId, "revoke-key");
        (await Atm.RegisterAsync(await CreateCodeAsync(DeviceId), CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task CodeOfAnotherDevice_withNothingUnfinished_changesTheDevice()
    {
        await StartAsync(withCode: true);

        (await Atm.RegisterAsync(await CreateCodeAsync(await CreateDeviceAsync()), CancellationToken)).ShouldBeNull();
        await RestartAsync();

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>A service person only sets the new code and starts the device again.</summary>
    [Fact]
    public async Task Key_revoked_isReplacedWithTheCodeFromTheSettings()
    {
        await StartAsync(withCode: true);
        await StopAsync();
        await AdminDoesAsync(DeviceId, "revoke-key");

        await StartAsync(withCode: true);

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The server knows the new key already, but the device could not store it.</summary>
    [Fact]
    public async Task KeyChange_interruptedBeforeTheKeyIsStored_isFinishedLater()
    {
        await StartAsync(withCode: true);
        await AdminDoesAsync(DeviceId, "revoke-key");
        var code = await CreateCodeAsync(DeviceId);
        var obstacle = Directory.CreateDirectory(Path.Combine(DataDirectory, "device.key.tmp"));
        await Should.ThrowAsync<UnauthorizedAccessException>(() => Atm.RegisterAsync(code, CancellationToken));
        obstacle.Delete();
        await StopAsync();

        await StartAsync(code: code);

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        await RestartAsync();
        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    [Fact]
    public async Task RegistrationCode_refused_isNotTriedForEver()
    {
        // The code of no device. Every attempt would count against the limit of the address.
        await StartAsync(code: "00000000000000000000000000000000");
        await StepAsync();
        await StepAsync();

        View.Reason.ShouldBe(OutOfServiceReason.NotRegistered);
        Logs.Messages.Count(message => message.StartsWith("The registration was refused", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Theory]
    [InlineData("WaitingForScan", nameof(AtmScreen.ChooseAmount))]
    [InlineData("WaitingForConsent", nameof(AtmScreen.WaitForConsent))]
    [InlineData("Ended", nameof(AtmScreen.ChooseAmount))]
    public async Task Session_openDuringRestart_isContinuedOnlyWhenItWasScanned(string status, string screen)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        Sessions.Status = status;

        await RestartAsync();
        await StepAsync();

        View.Screen.ToString().ShouldBe(screen);
        Sessions.Status.ShouldBe(status == "WaitingForConsent" ? status : "Ended");
    }

    [Fact]
    public async Task Session_alreadyPaidOut_isNotContinuedAfterRestart()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        await StepAsync();

        await RestartAsync();
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
        Dispenser.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Device_busyOnTheServer_startsNothing()
    {
        await StartAsync(withCode: true);
        Sessions.IsBusy = true;

        (await Atm.StartAsync(38_000, CancellationToken)).ShouldBe(StartAnswer.Busy);

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    /// <summary>The platform does not end such a session by itself, and refuses the next customer until somebody does.</summary>
    [Fact]
    public async Task Command_expiredBeforeTheDeviceSawIt_isGivenBack()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        PassTime(TimeSpan.FromSeconds(31));
        // An earlier wish to cancel was refused. The next one must not get the same answer again.
        await Atm.CancelAsync(CancellationToken);
        View.Screen.ShouldBe(AtmScreen.Dispensing);

        Sessions.IsCancellable = true;
        PassTime(TimeSpan.FromSeconds(40));
        await StepAsync();

        Dispenser.Calls.ShouldBe(0);
        Sessions.Status.ShouldBe("Ended");
        View.Screen.ShouldBe(AtmScreen.Ended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_expiredDuringTheClaim_isGivenBack(bool restart)
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync();
        Sessions.IsCancellable = true;
        Network.LosesRequest = "/claim";
        await StepAsync();
        PassTime(TimeSpan.FromSeconds(31));
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.NotDispensed);
        LoseNothing();
        Network.LosesRequest = "/cancel";
        if (restart)
        {
            await RestartAsync();
        }

        await StepAsync();
        await StepAsync();
        Sessions.Status.ShouldBe("Authorized");
        Network.LosesRequest = null;
        await StepAsync();

        Sessions.Status.ShouldBe("Ended");
        Dispenser.Calls.ShouldBe(0);
        (await EventsAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Command_withdrawnByThePlatform_endsTheOperation()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        Sessions.Status = "Authorized";
        await StepAsync();
        View.Screen.ShouldBe(AtmScreen.Dispensing);

        Sessions.Status = "Ended";
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.Ended);
    }

    /// <summary>A command that does not belong to the customer in front of the device must not pay out.</summary>
    [Fact]
    public async Task CommandForAnotherAmount_ordered_isNotClaimed()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        var order = await AuthorizeAsync(50_000);

        await StepAsync();

        Dispenser.Calls.ShouldBe(0);
        (await EventsAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Command_orderedWithoutCustomer_isNotClaimed()
    {
        await StartAsync(withCode: true);
        var order = await AuthorizeAsync();

        await StepAsync();
        await StepAsync();

        Dispenser.Calls.ShouldBe(0);
        (await EventsAsync(order)).ShouldBeEmpty();
    }

    [Fact]
    public async Task Journal_changedByHand_stopsTheDevice()
    {
        await StartAsync(withCode: true);
        await StopAsync();
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(DataDirectory, "journal.db")};Pooling=False"))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE entries SET signature = randomblob(64)";
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        await StartAsync();

        (View.Screen, View.Reason).ShouldBe((AtmScreen.OutOfService, OutOfServiceReason.JournalBroken));
        (await Atm.StartAsync(10_000, CancellationToken)).ShouldBe(StartAnswer.NotPossible);
        Logs.Messages.ShouldContain(message => message.Contains("The journal was changed from entry 1", StringComparison.Ordinal));
        await AdminDoesAsync(DeviceId, "revoke-key");
        // A new key would sign the changed journal as if nothing had happened.
        (await Atm.RegisterAsync(await CreateCodeAsync(DeviceId), CancellationToken)).ShouldBe("journal_broken");
    }

    [Fact]
    public async Task Registration_withLostAnswer_isRepeatedWithTheSameKey()
    {
        Network.LosesAnswer = "/registration";
        await StartAsync(withCode: true);
        View.Reason.ShouldBe(OutOfServiceReason.NotRegistered);

        Network.LosesAnswer = null;
        await StepAsync();

        View.Screen.ShouldBe(AtmScreen.ChooseAmount);
    }

    private void Lose(string path, bool answerOnly)
    {
        LoseNothing();
        if (answerOnly)
        {
            Network.LosesAnswer = path;
        }
        else
        {
            Network.LosesRequest = path;
        }
    }

    private void LoseNothing() => (Network.LosesAnswer, Network.LosesRequest) = (null, null);
}
