extern alias DeviceSimulator;

using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using DeviceSimulator::CashBridge.Simulators.Device.Cash;
using Microsoft.Data.Sqlite;
using Radzen.Blazor;

namespace CashBridge.IntegrationTests.DeviceSimulator;

/// <summary>The part of the page for the service person, which the customer does not see.</summary>
public sealed class AtmPanelTests(PostgresFixture postgres) : AtmScreenTest(postgres)
{
    private const string Zl = "\u00a0z\u0142";

    [Fact]
    public async Task Device_working_isReadyOrBusy()
    {
        await OpenRegisteredAsync();
        See(Panel, "Ready Accepting customers.", "Demo panel, not visible to the customer");

        await StartWithdrawalAsync();
        See(Panel, "Ready Withdrawal in progress.");
    }

    [Fact]
    public async Task Device_notRegistered_isRegisteredWithCode()
    {
        await StartAsync();
        Open();
        SeeHeading("ATM temporarily out of service");
        See(Panel, "Not registered Enter the code from the administrator.");
        CassetteRows()[0].ShouldBe($"500{Zl} 0");

        await RegisterAsync("wrong-code");
        See(Panel, "The code was not accepted. Check it or ask for a new one.");
        Page.Find("#registration-code").GetAttribute("value").ShouldBe("wrong-code");
        FocusCalls.ShouldBe([Page.FindComponent<RadzenTextBox>().Instance.Element.Id]);

        await RegisterAsync(await CreateCodeAsync(DeviceId));
        await StepAsync();
        SeeHeading("How much do you want to withdraw?");
        See(Panel, "Ready");
    }

    [Fact]
    public async Task Registration_withoutConnection_canBeRepeated()
    {
        await StartAsync();
        Open();
        var code = await CreateCodeAsync(DeviceId);
        Network.LosesRequest = "/registration";

        await RegisterAsync(code);
        See(Panel, "CashBridge is not responding. Try again.");
        Network.LosesRequest = null;
        await RegisterAsync(code);
        await StepAsync();

        See(Panel, "Ready");
    }

    // A browser puts named fields in the address when the form is sent before the page is live.
    [Fact]
    public async Task RegistrationCode_typed_staysOutOfTheAddressAndTheLogs()
    {
        await StartAsync();
        Open();

        Page.Find("#registration-code").HasAttribute("name").ShouldBeFalse();
        await RegisterAsync("secret-code");
        Logs.Messages.ShouldNotContain(message => message.Contains("secret-code", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Connection_lost_isExplainedOnlyInThePanel()
    {
        await OpenRegisteredAsync();
        Network.LosesRequest = "/device";
        PassTime(TimeSpan.FromSeconds(10));
        Network.LosesRequest = "";

        await StepAsync();

        See(Panel, "No connection Reconnecting. It will return to work by itself.");
        SeeHeading("ATM temporarily out of service");
        DoNotSee(Customer, "connection");
    }

    [Fact]
    public async Task Cassettes_empty_areLoaded()
    {
        await OpenRegisteredAsync();
        await EmptyCassettesAsync();
        See(Panel, "No cash Nothing can be paid out with these notes.");

        await PressAsync("Load cassettes", Panel);

        See(Panel, "Ready");
        SeeHeading("How much do you want to withdraw?");
    }

    [Fact]
    public async Task Result_unknown_isExplainedByCounting()
    {
        await StartUnknownResultAsync(notes => notes);
        See(Panel, "Cash must be counted Cash will need to be counted in a moment.");
        ButtonsOf(Panel).ShouldNotContain("Cash counted");
        await PressAsync("Finish");
        See(Panel, "Work stopped during a withdrawal and it is not known how much was paid out.");

        await PressAsync("Cash counted", Panel);
        See(Panel, "Have the notes in the cassettes been counted? The withdrawal result will be sent.");
        await PressAsync("Back", Panel);
        Atm.Current.Reason.ToString().ShouldBe("CashMustBeCounted");
        await PressAsync("Cash counted", Panel);
        await PressAsync("Yes, counted", Panel);
        await StepAsync();

        See(Panel, "Ready");
    }

    [Fact]
    public async Task Count_notMatchingTheWithdrawal_isRepeated()
    {
        // More notes are missing than this withdrawal could take.
        await StartUnknownResultAsync(notes => notes.Plus(notes));
        await PressAsync("Finish");

        await PressAsync("Cash counted", Panel);
        await PressAsync("Yes, counted", Panel);

        See(Panel, "Count again The number of notes does not match this withdrawal. The ATM still accepts no customers.");
        ButtonsOf(Panel).ShouldContain("Cash counted");
    }

    [Fact]
    public async Task Journal_changedByHand_asksForService()
    {
        await StartAsync(withCode: true);
        await StopAsync();
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(DataDirectory, "journal.db")};Pooling=False"))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE entries SET signature = x'00'";
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        await StartAsync();
        Open();

        See(Panel, "Journal damaged", "Call service.", "There are no entries that can be trusted.");
        // Nobody knows how many notes there are, so the panel must not claim that there are none.
        CassetteRows()[0].ShouldBe($"500{Zl} \u2013");
        SeeHeading("ATM temporarily out of service");
    }

    [Fact]
    public async Task Cassettes_shown_followTheWithdrawals()
    {
        await OpenRegisteredAsync();
        CassetteRows().ShouldContain($"500{Zl} 10");

        // Nine of ten notes.
        await StartWithdrawalAsync(450_000);
        await AuthorizeAsync(450_000);
        await StepAsync();

        Page.WaitForAssertion(() => CassetteRows().ShouldContain($"500{Zl} 1 low"));
        CassetteRows().ShouldContain($"200{Zl} 10");
    }

    [Fact]
    public async Task Journal_shown_namesEventsFromTheNewest()
    {
        await OpenRegisteredAsync("pl");
        await StartWithdrawalAsync(30_000);
        await AuthorizeAsync(30_000);
        await StepAsync();

        Page.WaitForAssertion(() => JournalRows().ShouldBe(
        [
            $"4 Wydano 300,00{Zl} 12:00:00",
            $"3 Zamiar wydania 300,00{Zl} 12:00:00",
            "2 Pr\u00f3ba przej\u0119cia polecenia 12:00:00",
            "1 Uzupe\u0142niono kasety 12:00:00",
        ]));
        ButtonsOf(Panel).ShouldNotContain("Poka\u017c starsze");
    }

    [Fact]
    public async Task Journal_long_showsOlderEntriesOnRequest()
    {
        await StartAsync(withCode: true);
        for (var i = 0; i < 11; i++)
        {
            (await Atm.LoadCassettesAsync(CancellationToken)).ShouldBeTrue();
        }

        Open();
        JournalRows().Count.ShouldBe(10);
        await PressAsync("Show older", Panel);

        JournalRows().Count.ShouldBe(12);
        ButtonsOf(Panel).ShouldNotContain("Show older");
    }

    [Fact]
    public async Task Journal_unreadable_isLoggedAndThePageLivesOn()
    {
        await OpenRegisteredAsync();
        LoseJournal();

        await Atm.FinishAsync(CancellationToken);

        Page.WaitForAssertion(() => Logs.Messages.ShouldContain(message => message.Contains("could not follow the device", StringComparison.Ordinal)));
        await PressAsync("Other amount");
        SeeHeading("Enter amount");
        JournalRows().Count.ShouldBe(1);
    }

    private async Task StartUnknownResultAsync(Func<Notes, Notes> dispensed)
    {
        Dispenser.Behaviour = dispensed;
        Dispenser.Ending = () => throw new IOException("The slot is jammed.");
        await OpenRegisteredAsync();
        await StartWithdrawalAsync(30_000);
        await AuthorizeAsync(30_000);
        await StepAsync();
        SeeHeading("We are checking the result");
    }

    private async Task EmptyCassettesAsync()
    {
        while (Atm.Check(100_000_000).Lower is { } most)
        {
            await StartWithdrawalAsync(most);
            await AuthorizeAsync(most);
            await StepAsync();
            await Atm.FinishAsync(CancellationToken);
        }
    }

    private async Task RegisterAsync(string code)
    {
        await Page.Find("#registration-code").ChangeAsync(code);
        await Page.Find($"{Panel} form").SubmitAsync();
    }

    private List<string> CassetteRows() => Rows(".cassettes");

    private List<string> JournalRows() => Rows(".journal");

    private List<string> Rows(string table) =>
        [.. Page.FindAll($"{table} tbody tr").Select(row => string.Join(' ', row.TextContent.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))];
}
