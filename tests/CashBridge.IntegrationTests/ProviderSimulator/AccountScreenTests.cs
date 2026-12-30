extern alias ProviderSimulator;

using System.Collections;
using System.Globalization;
using System.Resources;
using Bunit;
using CashBridge.IntegrationTests.Infrastructure;
using ProviderSimulator::CashBridge.Simulators.Provider;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;

namespace CashBridge.IntegrationTests.ProviderSimulator;

public sealed class AccountScreenTests(PostgresFixture postgres) : BankScreenTest(postgres)
{
    [Fact]
    public void Account_opened_showsFundsAndEmptyHistory()
    {
        Open($"/?account={Account}");

        See("Test account");
        See("1,000.00\u00a0z\u0142");
        See("No withdrawals yet.");
        Screen.FindAll("main a").Single(link => link.TextContent.Contains("Withdraw with QR code", StringComparison.Ordinal))
            .GetAttribute("href").ShouldBe($"/scan?account={Account}");
    }

    [Fact]
    public async Task FundsOnHold_shown_areTakenFromAvailable()
    {
        await PayAsync();

        Open($"/?account={Account}");

        See("500.00\u00a0z\u0142");
        See("Balance 1,000.00\u00a0z\u0142 \u00b7 on hold 500.00\u00a0z\u0142");
        See("In progress");
    }

    [Fact]
    public async Task ConsentLeft_accountOpened_isOfferedUntilItExpires()
    {
        var payment = (await Payments.ScanAsync(Account, Qr, CancellationToken)).Payment!;
        Open($"/?account={Account}");

        Screen.WaitForElement(".pending").GetAttribute("href").ShouldBe($"/payments/{payment.Id}");
        See("2:00");

        Wait(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3));
        await SeeLaterAsync("Expired");
        await PassTimeUntilAsync(() => Screen.FindAll(".pending").Count == 0, "no pending consent");
    }

    [Fact]
    public async Task ConsentLeft_cancelledAtTheAtm_isNoLongerOffered()
    {
        await Payments.ScanAsync(Account, Qr, CancellationToken);
        Open($"/?account={Account}");
        Screen.WaitForElement(".pending");
        CashBridge.Status = "Cancelled";

        await SeeLaterAsync("Cancelled");
        await PassTimeUntilAsync(() => Screen.FindAll(".pending").Count == 0, "no pending consent");
    }

    [Theory]
    [InlineData("en", "Europe/Warsaw", "today, 13:00", "yesterday, 13:00", "30 Dec 2025, 13:00")]
    [InlineData("pl", "Europe/Warsaw", "dzi\u015b, 13:00", "wczoraj, 13:00", "30 gru 2025, 13:00")]
    [InlineData("en", null, "today, 12:00 UTC", "yesterday, 12:00 UTC", "30 Dec 2025, 12:00 UTC")]
    [InlineData("en", "Not/AZone", "today, 12:00 UTC", "yesterday, 12:00 UTC", "30 Dec 2025, 12:00 UTC")]
    [InlineData("en", "Pacific/Kiritimati", "today, 2:00", "yesterday, 2:00", "31 Dec, 2:00")]
    public async Task History_shown_usesTheClockOfTheCustomer(
        string language, string? zone, string today, string yesterday, string older)
    {
        TimeZone = zone;
        await AddPaymentsAsync(TimeSpan.Zero, TimeSpan.FromDays(1), TimeSpan.FromDays(2));

        Open($"/withdrawals?account={Account}", language);

        See(today);
        See(yesterday);
        // Two days before 2 January in Kiritimati is still 31 December of the previous year.
        See(older.Replace("31 Dec,", "31 Dec 2025,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ManyWithdrawals_accountOpened_showsLatestAndLinksToTheRest()
    {
        await AddPaymentsAsync([.. Enumerable.Range(1, 6).Select(day => TimeSpan.FromDays(day))]);
        Open($"/?account={Account}");
        Screen.WaitForAssertion(() => Screen.FindAll(".withdrawal").Count.ShouldBe(5));

        await FollowAsync("All withdrawals");

        SeeHeading("Withdrawals");
        Screen.WaitForAssertion(() => Screen.FindAll(".withdrawal").Count.ShouldBe(6));
        Screen.Find("header a.back-link").GetAttribute("href").ShouldBe($"/?account={Account}");
    }

    [Fact]
    public void Languages_compared_haveTheSameTexts()
    {
        var texts = new ResourceManager(typeof(BankTexts));

        KeysOf(texts, "pl").ShouldBe(KeysOf(texts, string.Empty), ignoreOrder: true);
    }

    private async Task PayAsync()
    {
        var payment = (await Payments.ScanAsync(Account, Qr, CancellationToken)).Payment!;
        await Payments.ApproveAsync(payment.Id, Pin, CancellationToken);
    }

    private async Task AddPaymentsAsync(params TimeSpan[] ages)
    {
        var now = Clock.GetUtcNow();
        await using var db = await OpenDbAsync();
        foreach (var time in ages.Select(age => now - age))
        {
            db.Add(Payment.Scanned(Account, Guid.CreateVersion7(), 100, "PLN", "Demo Operator", "1 Test Street", time, time));
        }

        await db.SaveChangesAsync(CancellationToken);
    }

    private static List<string> KeysOf(ResourceManager texts, string language) =>
        [.. texts.GetResourceSet(CultureInfo.GetCultureInfo(language), createIfNotExists: true, tryParents: false)!
            .Cast<DictionaryEntry>().Select(entry => (string)entry.Key)];
}
