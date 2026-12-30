extern alias ProviderSimulator;

using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using ProviderSimulator::CashBridge.Simulators.Provider.Failures;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>The page that prepares a failure of the bank for the next withdrawal.</summary>
public sealed class BankFailureScreenTests(PostgresFixture postgres) : BankScreenTest(postgres)
{
    private const string LinkText = "Failures for the demo";

    private protected override bool AllowsFailures => true;

    [Fact]
    public async Task EveryFailure_chosen_isPreparedWithItsTime()
    {
        Open("/demo");
        SeeHeading("Failures");
        var heading = Screen.Find("h1").GetAttribute("blazor:elementreference");
        Screen.FindAll("main li").Count.ShouldBe(Enum.GetNames<BankFailure>().Length);

        foreach (var (name, failure, seconds) in new (string, BankFailure, int?)[]
        {
            ("No answer", BankFailure.Timeout, 60),
            ("Capture refused", BankFailure.RejectCapture, null),
            ("Duplicate consent", BankFailure.DuplicateCallback, null),
            ("Slow answer", BankFailure.Slow, 3),
        })
        {
            await PressAsync($"Prepare: {name}");

            See($"Ready: {name}");
            See("It happens once. Then the bank works normally again.");
            var armed = Prepared.Armed.ShouldHaveSingleItem();
            (armed.Key, armed.Value).ShouldBe((failure.ToString(), new FailureSettings(null, null, seconds)));
        }

        await PressAsync("Turn off");
        Prepared.Armed.ShouldBeEmpty();
        FocusedElements.Last().ShouldBe(heading);
    }

    [Fact]
    public async Task Silence_begun_canBeEnded()
    {
        Prepared.Arm(BankFailure.Timeout, new FailureSettings(null, null, 60));
        Open("/demo");
        See("Ready: No answer");

        Prepared.TakeTimeout().ShouldNotBeNull();
        Wait(TimeSpan.FromSeconds(1));

        See("The bank does not answer");
        See("CashBridge gets no answers for up to 60 seconds. The bank starts to answer by itself.");
        Screen.FindAll("main li").ShouldBeEmpty();

        await PressAsync("Answer again now");
        Prepared.IsSilent.ShouldBeFalse();
        Screen.FindAll("main li").Count.ShouldBe(4);
    }

    [Fact]
    public async Task AccountScreen_leadsToFailuresAndBack()
    {
        Open($"/?account={Account}");
        Screen.WaitForAssertion(() => LinkOf().ShouldBe(LinkText));

        Prepared.Arm(BankFailure.RejectCapture, new FailureSettings(null, null, null));
        await PassTimeUntilAsync(() => LinkOf() == $"{LinkText}: 1 ready", "1 ready");

        await FollowAsync(LinkText);
        SeeHeading("Failures");
        Screen.Find("header a").GetAttribute("href").ShouldBe($"/?account={Account}");
    }

    private string LinkOf() =>
        Screen.FindAll("main a").SingleOrDefault(link => link.GetAttribute("href")!.StartsWith("/demo", StringComparison.Ordinal))
            ?.QuerySelector("span")?.TextContent.Trim() ?? string.Empty;
}
