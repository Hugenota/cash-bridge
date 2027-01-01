extern alias DeviceSimulator;

using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Failures;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>The card of the service panel that prepares a failure for the next withdrawal.</summary>
public sealed class AtmFailureScreenTests(PostgresFixture postgres) : AtmScreenTest(postgres)
{
    private const string Card = ".failures";

    private protected override bool UsesRealDispenser => true;

    [Fact]
    public async Task EveryFailure_chosen_isPreparedWithItsTime()
    {
        await OpenRegisteredAsync();
        var heading = Page.Find($"{Card} h2").GetAttribute("blazor:elementreference");
        ButtonsOf(Card).Count.ShouldBe(Enum.GetNames<DeviceFailure>().Length);

        foreach (var (name, failure, seconds) in new (string, DeviceFailure, int?)[]
        {
            ("Cash jam", DeviceFailure.JamBeforeDispense, null),
            ("Partial payout", DeviceFailure.PartialDispense, null),
            ("Lost connection", DeviceFailure.DisconnectAfterDispense, 120),
            ("Late result", DeviceFailure.LateResult, 100),
            ("Duplicate result", DeviceFailure.DuplicateResult, null),
            ("Cash taken back", DeviceFailure.CashRetracted, null),
        })
        {
            await PressAsync($"Prepare: {name}", Card);

            See(Card, $"Ready: {name}", "It happens once. Then the ATM works normally again.");
            var armed = Failures.Status.Armed.ShouldHaveSingleItem();
            (armed.Key, armed.Value).ShouldBe((failure.ToString(), new FailureSettings(null, seconds)));
        }

        await PressAsync("Turn off", Card);
        Failures.Status.Armed.ShouldBeEmpty();
        FocusCalls.Last().ShouldBe(heading);
    }

    [Fact]
    public async Task ConnectionLost_afterTheCash_comesBackByItself()
    {
        await OpenRegisteredAsync();
        await PressAsync("Prepare: Lost connection", Card);
        await PayOutAsync();

        See(Card, "The ATM is offline", "1:59", "CashBridge does not know it yet. The connection comes back by itself.");
        ButtonsOf(Card).ShouldBe(["Reconnect now"]);

        PassTime(TimeSpan.FromSeconds(118));
        See(Card, "0:01");
        Wait(1);
        DoNotSee(Card, "CashBridge does not know it yet");
        ButtonsOf(Card).ShouldContain("Prepare: Lost connection");
    }

    [Fact]
    public async Task ConnectionLost_withoutEnd_waitsForThePerson()
    {
        await OpenRegisteredAsync();
        Failures.Arm(DeviceFailure.DisconnectAfterDispense, new FailureSettings(null, null));
        await PayOutAsync();

        See(Card, "The ATM is offline", "The ATM stays offline until you reconnect it.");
        Page.FindAll($"{Card} [role=timer]").ShouldBeEmpty();

        await PressAsync("Reconnect now", Card);
        Failures.IsDisconnected.ShouldBeFalse();
        DoNotSee(Card, "CashBridge does not know it yet");
    }

    [Fact]
    public async Task ResultHeldBack_canBeSentNow()
    {
        await OpenRegisteredAsync();
        await PressAsync("Prepare: Late result", Card);
        await PayOutAsync();

        See(Card, "The result waits", "1:39", "The ATM is online, but holds back its report.");

        await PressAsync("Send the result now", Card);
        Failures.AreResultsLate.ShouldBeFalse();
    }

    private async Task PayOutAsync()
    {
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        await StepAsync();
        Failures.Status.Armed.ShouldBeEmpty();
        // The card looks at the state every second.
        Wait(1);
    }
}
