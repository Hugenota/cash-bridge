extern alias DeviceSimulator;

using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Cash;

namespace CashBridge.IntegrationTests.DeviceSimulator;

public sealed class AtmCustomerScreenTests(PostgresFixture postgres) : AtmScreenTest(postgres)
{
    private const string Zl = "\u00a0z\u0142";

    [Fact]
    public async Task Withdrawal_fromAmountToCash_showsEveryStep()
    {
        await OpenRegisteredAsync();
        SeeHeading("How much do you want to withdraw?");
        TextOf("header").ShouldContain("Operator <script> 1 Test Street");
        ButtonsOf(Customer).ShouldBe([$"50{Zl}", $"100{Zl}", $"200{Zl}", $"300{Zl}", $"500{Zl}", $"1,000{Zl}", "Other amount"]);

        await PressAsync($"300{Zl}");
        SeeHeading("Scan the code with your bank\u2019s app");
        See(Customer, $"300.00{Zl}", "Open your bank\u2019s app.", "Code valid for 2:00");

        Sessions.Status = "WaitingForConsent";
        await StepAsync();
        SeeHeading("Confirm the withdrawal in the app");
        See(Customer, $"300.00{Zl}", "Stay at the ATM. Time left: 2:00");

        var order = await AuthorizeAsync(30_000);
        var paying = new TaskCompletionSource();
        Dispenser.Ending = () => paying.Task;
        var step = StepAsync();
        SeeHeading("Preparing your cash");
        See(Customer, $"300.00{Zl}", "Do not leave the ATM.");
        ButtonsOf(Customer).ShouldBeEmpty();

        paying.SetResult();
        await step;
        SeeHeading("Take your cash");
        See(Customer, $"300.00{Zl}", $"1\u00a0\u00d7\u00a0200{Zl}, 1\u00a0\u00d7\u00a0100{Zl}");
        (await EventsAsync(order)).ShouldBe(["claimed", "reported 30000"]);

        await PressAsync("Finish");
        SeeHeading("How much do you want to withdraw?");
    }

    [Fact]
    public async Task Result_leftAlone_disappearsByItself()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        await AuthorizeAsync();
        await StepAsync();
        SeeHeading("Take your cash");

        PassTime(TimeSpan.FromSeconds(20));
        await StepAsync();

        SeeHeading("How much do you want to withdraw?");
    }

    // The code gives the right to take the withdrawal over, so it may be seen only as a picture.
    [Fact]
    public async Task QrCode_shown_isDescribedWithoutItsContent()
    {
        await OpenRegisteredAsync();

        await StartWithdrawalAsync(50_000);

        SeeHeading("Scan the code with your bank\u2019s app");
        Page.Find("[role=img]").GetAttribute("aria-label").ShouldBe($"QR code for a withdrawal of 500.00{Zl}");
        Page.FindAll("[role=img] svg").Count.ShouldBe(1);
        Page.Markup.ShouldNotContain("secret-token");
        Logs.Messages.ShouldNotContain(message => message.Contains("secret-token", StringComparison.Ordinal));
    }

    // The customer may have scanned the code in the last second, so only the server ends the operation.
    [Fact]
    public async Task Time_endedWithoutNews_waitsForTheServer()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();

        Wait(125);
        SeeHeading("Scan the code with your bank\u2019s app");
        See(Customer, "Checking the code\u2026");
        DoNotSee(Customer, "Code valid for");

        (Sessions.Status, Sessions.ExpiresAt) = ("WaitingForConsent", Api.Clock.GetUtcNow().AddSeconds(100));
        await StepAsync();
        SeeHeading("Confirm the withdrawal in the app");
        See(Customer, "Time left: 1:40");

        Wait(101);
        SeeHeading("Confirm the withdrawal in the app");
        See(Customer, "Checking your consent\u2026");
    }

    [Fact]
    public async Task Time_passing_isAnnouncedOnlyThreeTimes()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        Page.Find("[role=timer]").Closest("[aria-hidden=true]").ShouldNotBeNull();
        var announced = new List<string>();

        for (var second = 0; second < 119; second++)
        {
            Wait(1);
            var text = await Page.InvokeAsync(() => TextOf(".time-announcement"));
            if (text.Length > 0 && announced.LastOrDefault() != text)
            {
                announced.Add(text);
            }
        }

        announced.ShouldBe(["60 seconds left", "30 seconds left", "10 seconds left"]);
    }

    [Fact]
    public async Task Connection_lostDuringOperation_keepsTheScreen()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        DoNotSee(Customer, "Reconnecting");

        Network.LosesRequest = Sessions.Opened[^1].ToString();
        await StepAsync();
        SeeHeading("Scan the code with your bank\u2019s app");
        See(Customer, "Reconnecting. Stay at the ATM.");

        Network.LosesRequest = null;
        await StepAsync();
        DoNotSee(Customer, "Reconnecting");
    }

    [Theory]
    [InlineData("WaitingForScan", "Cancel")]
    [InlineData("WaitingForConsent", "Cancel withdrawal")]
    public async Task Withdrawal_cancelled_returnsToAmounts(string status, string button)
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        Sessions.Status = status;
        await StepAsync();

        await PressAsync(button);

        SeeHeading("How much do you want to withdraw?");
        Sessions.CancelKeys.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Withdrawal_cancelledTooLate_goesOnWithoutError()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        Sessions.Status = "WaitingForConsent";
        await StepAsync();
        Sessions.Status = "Authorized";

        await PressAsync("Cancel withdrawal");

        SeeHeading("Preparing your cash");
        Page.FindAll("[role=alert]").Where(alert => alert.Id != "blazor-error-ui").ShouldBeEmpty();
    }

    [Fact]
    public async Task PartOfCash_paidOut_saysWhatTheBankWillTake()
    {
        Dispenser.Behaviour = notes => new Notes(notes.Where(note => note.Key == 20_000));
        await OpenRegisteredAsync();
        await StartWithdrawalAsync(30_000);
        var order = await AuthorizeAsync(30_000);

        await StepAsync();

        SeeHeading($"Take 200.00{Zl}");
        See(Customer, $"The ATM could not pay the full 300.00{Zl}.", $"Your bank will take only 200.00{Zl}.", $"Transaction number: {order.TransactionId.Value.ToString()[..13]}");
        TextOf(Customer).ShouldNotContain(order.TransactionId.Value.ToString());
        ButtonsOf(Customer).ShouldBe(["Finish"]);
    }

    [Fact]
    public async Task NoCash_paidOut_offersAnotherTry()
    {
        Dispenser.Behaviour = _ => Notes.None;
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        await AuthorizeAsync();

        await StepAsync();

        SeeHeading("No cash was paid out");
        See(Customer, "Your bank will release the held funds.", "Transaction number:");
        ButtonsOf(Customer).ShouldBe(["Finish", "New withdrawal"]);
        await PressAsync("New withdrawal");
        SeeHeading("How much do you want to withdraw?");
    }

    // Another try could take the money twice, so the screen does not offer it.
    [Fact]
    public async Task Result_unknown_explainsAndOffersNoOtherTry()
    {
        Dispenser.Ending = () => throw new IOException("The slot is jammed.");
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        await AuthorizeAsync();

        await StepAsync();

        SeeHeading("We are checking the result");
        See(Customer, "The funds stay on hold until this is resolved.", "Transaction number:");
        ButtonsOf(Customer).ShouldBe(["Finish"]);
        Page.FindAll(".result .tone-attention").Count.ShouldBe(1);

        await PressAsync("Finish");
        SeeHeading("ATM temporarily out of service");
        See(Customer, "Please use another ATM.");
        ButtonsOf(Customer).ShouldBeEmpty();
    }

    [Fact]
    public async Task Withdrawal_endedByTheBank_pointsToItsApp()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync();
        Sessions.Status = "WaitingForConsent";
        await StepAsync();
        Sessions.Status = "Ended";

        await StepAsync();

        SeeHeading("The withdrawal did not go through");
        See(Customer, "No cash was paid out. See your bank\u2019s app for details.");
        ButtonsOf(Customer).ShouldBe(["Finish", "New withdrawal"]);
    }

    [Fact]
    public async Task Code_expired_canBeReplacedForTheSameAmount()
    {
        await OpenRegisteredAsync();
        await StartWithdrawalAsync(50_000);
        PassTime(TimeSpan.FromSeconds(120));
        Sessions.Status = "Ended";
        await StepAsync();
        SeeHeading("The code has expired");
        See(Customer, "Nobody scanned it, so no money was taken.");

        await PressAsync($"Show a new code for 500{Zl}");

        SeeHeading("Scan the code with your bank\u2019s app");
        See(Customer, $"500.00{Zl}");
        Sessions.Opened.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(true, "The previous withdrawal is still finishing. Try again in a moment.")]
    [InlineData(false, "The withdrawal could not start. Try again.")]
    public async Task Withdrawal_notStarted_saysWhyOnTheFirstScreen(bool isBusy, string expected)
    {
        await OpenRegisteredAsync();
        Sessions.IsBusy = isBusy;
        Network.LosesRequest = isBusy ? null : "/sessions";

        await PressAsync($"100{Zl}");

        if (isBusy)
        {
            See(Customer, expected);
            Sessions.IsBusy = false;
            await PressAsync($"100{Zl}");
            SeeHeading("Scan the code with your bank\u2019s app");
            DoNotSee(Customer, expected);
        }
        else
        {
            // Without a connection the ATM closes. The reason is for the panel.
            SeeHeading("ATM temporarily out of service");
            Network.LosesRequest = null;
            await StepAsync();
            SeeHeading("How much do you want to withdraw?");
        }
    }

    [Fact]
    public async Task Refusal_shown_disappearsWithTheNextAction()
    {
        await OpenRegisteredAsync();
        Sessions.IsBusy = true;
        await PressAsync($"100{Zl}");
        TextOf(".notice").ShouldContain("The previous withdrawal is still finishing.");

        await PressAsync("Other amount");
        Page.FindAll(".notice").ShouldBeEmpty();
        await PressAsync("Back");
        Page.FindAll(".notice").ShouldBeEmpty();
    }

    [Fact]
    public async Task TypedAmount_refused_isExplainedOnTheFirstScreen()
    {
        await OpenRegisteredAsync();
        Sessions.IsBusy = true;
        await PressAsync("Other amount");
        await PressAsync("5");
        await PressAsync("0");

        await PressAsync("Confirm amount");

        SeeHeading("How much do you want to withdraw?");
        TextOf(".notice").ShouldContain("The previous withdrawal is still finishing.");
    }

    // The next customer must not find the amount of the previous one.
    [Fact]
    public async Task OtherAmount_leftAlone_isForgottenAfterAMinute()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");
        Wait(50);
        await PressAsync("7");
        Wait(59);
        SeeHeading("Enter amount");

        Wait(2);

        SeeHeading("How much do you want to withdraw?");
        await PressAsync("Other amount");
        TextOf("output").ShouldBe($"0{Zl}");
    }

    // The browser takes the focus away from a button that is disabled during the call.
    [Fact]
    public async Task Withdrawal_refused_returnsFocusToTheHeading()
    {
        await OpenRegisteredAsync();
        Sessions.IsBusy = true;

        await PressAsync($"100{Zl}");

        Page.WaitForAssertion(() => Focus.Invocations["focusHeading"].Count.ShouldBe(1));
    }

    [Fact]
    public async Task OtherAmount_entered_startsTheWithdrawal()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");
        SeeHeading("Enter amount");
        ButtonOf(Customer, "Confirm amount").HasAttribute("disabled").ShouldBeTrue();

        foreach (var key in new[] { "0", "3", "8", "7", "Delete", "0" })
        {
            await PressAsync(key);
        }

        TextOf("output").ShouldBe($"380{Zl}");
        await PressAsync("Confirm amount");

        SeeHeading("Scan the code with your bank\u2019s app");
        Atm.Current.Amount.ShouldBe(38_000);
    }

    [Fact]
    public async Task ImpossibleAmount_entered_offersTheNearestOnes()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");
        foreach (var key in "135")
        {
            await PressAsync(key.ToString());
        }

        See(Customer, $"This ATM cannot pay exactly 135{Zl}. Choose the nearest amount:");
        ButtonOf(Customer, "Confirm amount").HasAttribute("disabled").ShouldBeTrue();
        await PressAsync($"140{Zl}");

        Atm.Current.Amount.ShouldBe(14_000);
    }

    [Fact]
    public async Task AmountAboveTheLimit_entered_offersOnlyTheLowerOne()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");

        foreach (var key in "99999999")
        {
            await PressAsync(key.ToString());
        }

        TextOf("output").ShouldBe($"999,999{Zl}");
        Page.FindAll(".nearest button").Count.ShouldBe(1);
    }

    [Fact]
    public async Task Keyboard_used_worksLikeTheKeypad()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");

        foreach (var key in new[] { "1", "x", "5", "7", "Backspace", "0" })
        {
            await Page.Find("h1").KeyDownAsync(key);
        }

        TextOf("output").ShouldBe($"150{Zl}");
        await Page.Find("h1").KeyDownAsync("Enter");
        SeeHeading("Scan the code with your bank\u2019s app");
        Atm.Current.Amount.ShouldBe(15_000);
    }

    // The browser presses the focused button on Enter, so the screen must not confirm the amount as well.
    [Fact]
    public async Task Enter_onAButton_confirmsNothing()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");
        await PressAsync("5");
        await PressAsync("0");

        await ButtonOf(Customer, "5").KeyDownAsync("Enter");
        await ButtonOf(Customer, "Back").KeyDownAsync("Enter");
        await ButtonOf(Customer, "0").KeyDownAsync("0");

        TextOf("output").ShouldBe($"500{Zl}");
        Sessions.Opened.ShouldBeEmpty();
    }

    [Fact]
    public async Task OtherAmount_givenUp_returnsAndForgetsIt()
    {
        await OpenRegisteredAsync();
        await PressAsync("Other amount");
        await PressAsync("7");

        await PressAsync("Back");
        SeeHeading("How much do you want to withdraw?");
        await PressAsync("Other amount");

        TextOf("output").ShouldBe($"0{Zl}");
    }

    [Fact]
    public async Task Screen_reloaded_showsTheSameStep()
    {
        await StartAsync(withCode: true);
        await StartWithdrawalAsync();
        PassTime(TimeSpan.FromSeconds(20));

        Open();

        SeeHeading("Scan the code with your bank\u2019s app");
        See(Customer, "Code valid for 1:40");
    }

    [Fact]
    public async Task Screen_changed_movesFocusToItsHeading()
    {
        await OpenRegisteredAsync();
        Focus.Invocations.ShouldBeEmpty();

        await PressAsync("Other amount");
        Page.WaitForAssertion(() => Focus.Invocations["focusHeading"].Count.ShouldBe(1));
        await StartWithdrawalAsync();
        Page.WaitForAssertion(() => Focus.Invocations["focusHeading"].Count.ShouldBe(2));

        // The same screen again.
        await StepAsync();
        Wait(3);
        Focus.Invocations["focusHeading"].Count.ShouldBe(2);
    }
}
