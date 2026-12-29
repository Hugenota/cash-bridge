extern alias ProviderSimulator;

using System.Net;
using System.Text.RegularExpressions;
using CashBridge.IntegrationTests.Infrastructure;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>What the customer does too early, too late, or with the history of the browser.</summary>
public sealed partial class BankScreenEdgeCaseTests(PostgresFixture postgres) : BankScreenTest(postgres)
{
    /// <summary>
    /// Two steps back in the browser go from one payment straight to another. The amount on the screen must always be the
    /// one that the buttons confirm (QR-1), so not even the time until the next refresh may show the previous payment.
    /// </summary>
    [Fact]
    public async Task AnotherPayment_openedFromTheHistory_neverShowsThePreviousOne()
    {
        var first = await ScanAsync(50_000, "1 First Street");
        var second = await ScanAsync(20_000, "2 Second Street");
        Open($"/payments/{second}");
        See("2 Second Street");

        await GoAsync($"/payments/{first}");

        // The clock stands still, so no timer can help.
        See("1 First Street");
        See("500.00");
        TextOf("main").ShouldNotContain("2 Second Street");
    }

    /// <summary>
    /// Until the screen is live, the browser itself sends a form, and puts its named fields in the address. The code has a
    /// token, which must never be there: it stays in the history and in logs.
    /// </summary>
    [Fact]
    public async Task CodeSentBeforeTheScreenIsLive_doesNotGoToTheAddress()
    {
        using var client = Bank.CreateClient();

        var html = await client.GetStringAsync(new Uri("/scan", UriKind.Relative), CancellationToken);

        var form = FormTag.Match(html).Value;
        var field = CodeField.Match(html).Value;
        form.ShouldNotBeEmpty();
        field.ShouldNotBeEmpty();
        (form.Contains("method=\"post\"", StringComparison.OrdinalIgnoreCase)
            || !field.Contains(" name=", StringComparison.Ordinal)
            || field.Contains(" disabled", StringComparison.Ordinal)).ShouldBeTrue($"{form} {field}");
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/scan")]
    [InlineData("/withdrawals")]
    public async Task BrokenAccountInTheAddress_opened_isNotAnErrorOfTheServer(string path)
    {
        using var client = Bank.CreateClient();

        using var response = await client.GetAsync(new Uri($"{path}?account=abc", UriKind.Relative), CancellationToken);

        ((int)response.StatusCode).ShouldBeLessThan((int)HttpStatusCode.InternalServerError);
    }

    private async Task<Guid> ScanAsync(long amount, string address)
    {
        (CashBridge.Status, CashBridge.Amount) = (null, amount);
        CashBridge.ChangeClaimed = session =>
        {
            session["transactionId"] = Guid.CreateVersion7();
            session["deviceAddress"] = address;
        };

        return (await Payments.ScanAsync(Account, Qr, CancellationToken)).Payment!.Id;
    }

    [GeneratedRegex("<form[^>]*>")]
    private static partial Regex FormTag { get; }

    [GeneratedRegex("<input[^>]*id=\"code\"[^>]*>")]
    private static partial Regex CodeField { get; }
}
