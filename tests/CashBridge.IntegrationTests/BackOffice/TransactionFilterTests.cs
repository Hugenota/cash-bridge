extern alias BackOffice;

using BackOffice::CashBridge.BackOffice.Transactions;

namespace CashBridge.IntegrationTests.BackOffice;

public sealed class TransactionFilterTests
{
    private const string Atm = "019b6a00-0000-7000-8000-000000000001";
    private const string Bank = "019b6a00-0000-7000-8000-00000000000a";
    private const string Number = "019b6a4f-7c21-7d3e-9a10-5b2f6c8e4d17";

    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 4, 41, TimeSpan.Zero);

    [Theory]
    [InlineData("")]
    [InlineData("?state=attention")]
    [InlineData("?number=019b6a4f-7c21")]
    [InlineData("?period=7d&page=3")]
    [InlineData("?period=custom&from=2026-12-01&to=2026-12-24")]
    [InlineData("?state=completed&period=30d&atm=" + Atm + "&bank=" + Bank + "&sort=amount&order=asc&page=2")]
    [InlineData("?operator=" + Atm)]
    [InlineData("?order=asc")]
    public void Address_readAndWritten_staysTheSame(string query) => TransactionFilter.Parse(query).ToQuery().ShouldBe(query);

    // The address can come from anybody, so only known values pass and the rest gives the usual list.
    [Theory]
    [InlineData("?state=Completed%27--&period=99d&sort=Id;DROP&order=up&page=-1&atm=1&operator=x&bank=%3Cscript%3E&other=1")]
    [InlineData("?state=&page=1&period=24h&sort=createdAt&order=desc")]
    [InlineData("?page=1000001")]
    [InlineData("?period=custom&from=2026-12-24&to=2026-12-01")]
    [InlineData("?period=custom&from=2026-12-24")]
    [InlineData("?from=2026-12-24&to=2026-12-25")]
    public void Address_withUnknownValues_givesTheUsualList(string query) => TransactionFilter.Parse(query).ShouldBe(new TransactionFilter());

    /// <summary>There is no day after it, and an exception would close the whole screen.</summary>
    [Theory]
    [InlineData("?period=custom&from=2026-12-01&to=9999-12-31")]
    [InlineData("?period=custom&from=9999-12-31&to=9999-12-31")]
    [InlineData("?period=custom&from=0001-01-01&to=0001-01-01")]
    public void Address_withTheEdgeOfTheCalendar_stillGivesRequests(string address)
    {
        var filter = TransactionFilter.Parse(address);

        Should.NotThrow(() => filter.ToApiQuery(Now, null));
        Should.NotThrow(() => filter.ToPeriodQuery(Now));
    }

    [Theory]
    [InlineData("", "?from=2026-12-29T12:04:41Z&sort=createdAt&direction=desc&page=1&pageSize=25")]
    [InlineData("?period=7d", "?from=2026-12-23T12:04:41Z&sort=createdAt&direction=desc&page=1&pageSize=25")]
    [InlineData("?period=30d&page=2", "?from=2026-11-30T12:04:41Z&sort=createdAt&direction=desc&page=2&pageSize=25")]
    [InlineData(
        "?period=custom&from=2026-12-01&to=2026-12-24&sort=amount&order=asc",
        "?from=2026-12-01T00:00:00Z&to=2026-12-25T00:00:00Z&sort=amount&direction=asc&page=1&pageSize=25")]
    [InlineData(
        "?state=attention&bank=" + Bank,
        "?status=DispenseUnknown&status=ReconciliationRequired&from=2026-12-29T12:04:41Z&providerId=" + Bank
        + "&sort=createdAt&direction=desc&page=1&pageSize=25")]
    [InlineData("?number=" + Number, "?number=" + Number + "&sort=createdAt&direction=desc&page=1&pageSize=25")]
    public void Request_built_asksTheApiOnlyForKnownThings(string address, string expected) =>
        TransactionFilter.Parse(address).ToApiQuery(Now, null).ShouldBe(expected);

    [Fact]
    public void Devices_chosen_areRepeatedInTheRequest() =>
        new TransactionFilter().ToApiQuery(Now, [Guid.Parse(Atm), Guid.Parse(Bank)])
            .ShouldBe($"?deviceId={Atm}&deviceId={Bank}&from=2026-12-29T12:04:41Z&sort=createdAt&direction=desc&page=1&pageSize=25");

    [Theory]
    [InlineData(Number, true)]
    [InlineData("019b6a4f-7c21", true)]
    [InlineData(" 019B6A4F-7C21 ", true)]
    [InlineData("019b6a4f", false)]
    [InlineData("019b6a4f-7c21-", false)]
    [InlineData("019b6a4f7c217d3e9a105b2f6c8e4d17", false)]
    [InlineData("none", false)]
    public void Number_typed_isAcceptedWholeOrAsShownInTheList(string number, bool expected) =>
        new TransactionFilter { Number = TransactionFilter.CleanNumber(number) }.IsNumberValid.ShouldBe(expected);

    [Fact]
    public void Counts_ofPeriod_ignoreTheNumberAndOtherFilters() =>
        TransactionFilter.Parse("?period=7d&state=completed&number=019b6a4f-7c21&bank=" + Bank).ToPeriodQuery(Now).ShouldBe("?from=2026-12-23T12:04:41Z");
}
