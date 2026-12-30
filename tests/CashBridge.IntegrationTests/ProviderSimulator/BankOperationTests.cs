extern alias ProviderSimulator;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using CashBridge.IntegrationTests.Infrastructure;
using CashBridge.Providers;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using ProviderSimulator::CashBridge.Simulators.Provider.Customers;
using ProviderSimulator::CashBridge.Simulators.Provider.Failures;

namespace CashBridge.IntegrationTests.ProviderSimulator;

/// <summary>The API for CashBridge, called by the real adapter, so both sides of the protocol are checked together.</summary>
public sealed class BankOperationTests(PostgresFixture postgres) : BankTest(postgres), IAsyncDisposable
{
    private static readonly ParticipantId BankId = ParticipantId.New();

    private ServiceProvider _platform = null!;
    private Guid _account;
    private string _hold = null!;

    private BankFailures Failures => Bank.Services.GetRequiredService<BankFailures>();

    private IProviderGateway Gateway => _platform.GetRequiredService<IProviderGatewayRegistry>().Find(BankId).Value;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _account = await OpenAccountAsync(100_000);
        var scanned = await Payments.ScanAsync(_account, QrPrefix + CashBridgeStub.Token, CancellationToken);
        await Payments.ApproveAsync(scanned.Payment!.Id, Pin, CancellationToken);
        _hold = (await GetAccountAsync(_account)).Holds.Single().Id.ToString();

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Providers:{BankId.Value}:Adapter"] = "DemoBank",
            [$"Providers:{BankId.Value}:BaseAddress"] = "https://bank.test",
            [$"Providers:{BankId.Value}:ApiKey"] = ApiKey,
        }).Build();
        _platform = new ServiceCollection()
            .AddLogging()
            .AddSingleton(TimeProvider.System)
            .AddProvidersModule(configuration, new HostingEnvironment { EnvironmentName = Environments.Production })
            .AddHttpClient($"provider-{BankId.Value}").ConfigurePrimaryHttpMessageHandler(() => Bank.Server.CreateHandler()).Services
            .BuildServiceProvider();
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await _platform.DisposeAsync();
        await DisposeAsync();
    }

    [Fact]
    public async Task WholeHold_captured_lowersTheBalanceAndLeavesNoHold()
    {
        var result = await CaptureAsync(50_000);

        result.ShouldBe(new ProviderOperationResult.Confirmed(new Money(50_000, Currency.PLN)));
        await ShouldHaveAsync(balance: 50_000, available: 50_000);
        (await LastPaymentAsync()).ShouldBe((PaymentStatus.Completed, 50_000));
    }

    [Fact]
    public async Task PartOfHold_captured_returnsTheRestToTheCustomer()
    {
        await CaptureAsync(30_000);

        await ShouldHaveAsync(balance: 70_000, available: 70_000);
        (await LastPaymentAsync()).ShouldBe((PaymentStatus.Completed, 30_000));
    }

    [Fact]
    public async Task Hold_released_restoresAvailableFunds()
    {
        (await Gateway.ReleaseAsync(Guid.CreateVersion7(), _hold, CancellationToken))
            .ShouldBe(new ProviderOperationResult.Confirmed(null));

        await ShouldHaveAsync(balance: 100_000, available: 100_000);
        (await LastPaymentAsync()).Status.ShouldBe(PaymentStatus.Returned);
    }

    [Fact]
    public async Task Capture_repeatedFiftyTimesAtOnce_movesFundsOnce()
    {
        var id = Guid.CreateVersion7();

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => CaptureAsync(50_000, id)));

        results.ShouldAllBe(result => result is ProviderOperationResult.Confirmed);
        await ShouldHaveAsync(balance: 50_000, available: 50_000);
    }

    [Fact]
    public async Task HoldCaptured_capturedOrReleasedByAnotherOperation_isRejected()
    {
        await CaptureAsync(50_000);

        (await CaptureAsync(50_000)).ShouldBe(new ProviderOperationResult.Rejected("hold_captured"));
        (await Gateway.ReleaseAsync(Guid.CreateVersion7(), _hold, CancellationToken))
            .ShouldBe(new ProviderOperationResult.Rejected("hold_captured"));
        await ShouldHaveAsync(balance: 50_000, available: 50_000);
    }

    [Fact]
    public async Task CaptureAndRelease_atTheSameTime_haveOneWinner()
    {
        var results = await Task.WhenAll(
            CaptureAsync(50_000), Gateway.ReleaseAsync(Guid.CreateVersion7(), _hold, CancellationToken));

        results.Count(result => result is ProviderOperationResult.Confirmed).ShouldBe(1);
        var balance = results[0] is ProviderOperationResult.Confirmed ? 50_000 : 100_000;
        await ShouldHaveAsync(balance, balance);
    }

    [Fact]
    public async Task Release_repeatedByAnotherOperation_countsAsReleased()
    {
        await Gateway.ReleaseAsync(Guid.CreateVersion7(), _hold, CancellationToken);

        (await Gateway.ReleaseAsync(Guid.CreateVersion7(), _hold, CancellationToken))
            .ShouldBe(new ProviderOperationResult.Confirmed(null));
        (await CaptureAsync(1)).ShouldBe(new ProviderOperationResult.Rejected("hold_released"));
    }

    [Fact]
    public async Task HoldExpired_captured_isRejectedAndFundsAreFree()
    {
        Clock.Advance(TimeSpan.FromHours(24));

        await ShouldHaveAsync(balance: 100_000, available: 100_000);
        (await CaptureAsync(50_000)).ShouldBe(new ProviderOperationResult.Rejected("hold_expired"));
        await ShouldHaveAsync(balance: 100_000, available: 100_000);
    }

    [Theory]
    [InlineData(50_001, "PLN", "amount_exceeds_hold")]
    [InlineData(long.MaxValue, "PLN", "amount_exceeds_hold")]
    [InlineData(50_000, "EUR", "currency_mismatch")]
    public async Task WrongAmount_captured_isRejectedAndKeepsTheHold(long amount, string currency, string code)
    {
        var result = await Gateway.CaptureAsync(
            Guid.CreateVersion7(), _hold, new Money(amount, Currency.FromCode(currency).Value), CancellationToken);

        result.ShouldBe(new ProviderOperationResult.Rejected(code));
        await ShouldHaveAsync(balance: 100_000, available: 50_000, holds: 1);
    }

    [Theory]
    [InlineData("not-a-hold")]
    [InlineData("019b0000-0000-7000-8000-000000000000")]
    public async Task UnknownHold_captured_isRejected(string hold) =>
        (await Gateway.CaptureAsync(Guid.CreateVersion7(), hold, new Money(1, Currency.PLN), CancellationToken))
            .ShouldBe(new ProviderOperationResult.Rejected("hold_not_found"));

    [Fact]
    public async Task Account_credited_raisesTheBalance()
    {
        (await Gateway.CreditAsync(Guid.CreateVersion7(), _account.ToString(), new Money(20_000, Currency.PLN), CancellationToken))
            .ShouldBeOfType<ProviderOperationResult.Confirmed>();

        await ShouldHaveAsync(balance: 120_000, available: 70_000, holds: 1);
    }

    [Fact]
    public async Task UnknownAccount_credited_isRejected() =>
        (await Gateway.CreditAsync(Guid.CreateVersion7(), Guid.CreateVersion7().ToString(), new Money(1, Currency.PLN), CancellationToken))
            .ShouldBe(new ProviderOperationResult.Rejected("account_not_found"));

    [Theory]
    [InlineData(long.MaxValue - 100_000, true)]
    [InlineData(long.MaxValue - 99_999, false)]
    public async Task Credit_nearTheLargestBalance_isRejectedOnlyAboveIt(long amount, bool accepted)
    {
        var money = new Money(amount, Currency.PLN);

        var result = await Gateway.CreditAsync(Guid.CreateVersion7(), _account.ToString(), money, CancellationToken);

        result.ShouldBe(accepted
            ? new ProviderOperationResult.Confirmed(money)
            : new ProviderOperationResult.Rejected("balance_limit_exceeded"));
    }

    [Fact]
    public async Task RejectedOperation_repeatedLater_isStillRejected()
    {
        var id = Guid.CreateVersion7();
        var unknownHold = Guid.CreateVersion7().ToString();
        await Gateway.CaptureAsync(id, unknownHold, new Money(1, Currency.PLN), CancellationToken);

        (await Gateway.GetOperationAsync(id, CancellationToken)).ShouldBe(new ProviderOperationResult.Rejected("hold_not_found"));
    }

    [Fact]
    public async Task OperationId_reusedWithOtherContent_returns409AndChangesNothing()
    {
        var id = Guid.CreateVersion7();
        await CaptureAsync(10_000, id);

        using var response = await PutAsync(id, Body("capture", 20_000));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await ShouldHaveAsync(balance: 90_000, available: 90_000);
    }

    [Fact]
    public async Task OperationNeverSent_queried_returns404() =>
        (await Gateway.GetOperationAsync(Guid.CreateVersion7(), CancellationToken)).ShouldBeNull();

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task WrongKey_used_returns401AndChangesNothing(string? key)
    {
        using var response = await PutAsync(Guid.CreateVersion7(), Body("capture", 50_000), key);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await ShouldHaveAsync(balance: 100_000, available: 50_000, holds: 1);
    }

    [Fact]
    public async Task WrongKey_usedWithUnreadableBody_isRefusedBeforeReadingIt()
    {
        using var response = await PutAsync(Guid.CreateVersion7(), "{", "wrong-key");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("""{"type":"refund","holdId":"{hold}"}""")]
    [InlineData("""{"type":"capture","holdId":"{hold}"}""")]
    [InlineData("""{"type":"capture","amount":{"minorUnits":1,"currency":"PLN"}}""")]
    [InlineData("""{"type":"capture","holdId":"{hold}","amount":{"minorUnits":0,"currency":"PLN"}}""")]
    [InlineData("""{"type":"capture","holdId":"{hold}","amount":{"minorUnits":-5,"currency":"PLN"}}""")]
    [InlineData("""{"type":"capture","holdId":"{hold}","amount":{"minorUnits":1.5,"currency":"PLN"}}""")]
    [InlineData("""{"type":"capture","holdId":"{hold}","amount":{"minorUnits":1}}""")]
    [InlineData("""{"type":"release"}""")]
    [InlineData("""{"type":"release","holdId":"\u0000"}""")]
    [InlineData("""{"type":"capture","holdId":"{hold}","amount":{"minorUnits":1,"currency":"PL\u0000"}}""")]
    [InlineData("""{"type":"credit","amount":{"minorUnits":1,"currency":"PLN"}}""")]
    [InlineData("{")]
    [InlineData("null")]
    public async Task IncompleteOperation_sent_returns400AndIsNotRecorded(string body)
    {
        var id = Guid.CreateVersion7();

        using var response = await PutAsync(id, body.Replace("{hold}", _hold, StringComparison.Ordinal));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Gateway.GetOperationAsync(id, CancellationToken)).ShouldBeNull();
        await ShouldHaveAsync(balance: 100_000, available: 50_000, holds: 1);
    }

    /// <summary>One lost answer is not visible outside: the gateway asks what happened and sends again only without a record.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeout_once_isResolvedByTheGateway(bool? isPerformed)
    {
        Failures.Arm(BankFailure.Timeout, new FailureSettings(isPerformed, null, null));

        (await CaptureAsync(50_000)).ShouldBeOfType<ProviderOperationResult.Confirmed>();

        Failures.Armed.ShouldBeEmpty();
        await ShouldHaveAsync(balance: 50_000, available: 50_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeout_withSeconds_leavesTheOperationUnclearUntilTheyPass(bool isPerformed)
    {
        Failures.Arm(BankFailure.Timeout, new FailureSettings(isPerformed, null, 300));
        var id = Guid.CreateVersion7();

        (await CaptureAsync(50_000, id)).ShouldBeOfType<ProviderOperationResult.Unknown>();
        (await Gateway.GetOperationAsync(id, CancellationToken)).ShouldBeOfType<ProviderOperationResult.Unknown>();
        await ShouldHaveAsync(balance: isPerformed ? 50_000 : 100_000, available: 50_000, holds: isPerformed ? 0 : 1);

        Clock.Advance(TimeSpan.FromSeconds(300));

        if (isPerformed)
        {
            (await Gateway.GetOperationAsync(id, CancellationToken)).ShouldBeOfType<ProviderOperationResult.Confirmed>();
        }
        else
        {
            (await Gateway.GetOperationAsync(id, CancellationToken)).ShouldBeNull();
        }

        (await CaptureAsync(50_000, id)).ShouldBeOfType<ProviderOperationResult.Confirmed>();
        await ShouldHaveAsync(balance: 50_000, available: 50_000);
    }

    [Fact]
    public async Task Timeout_cleared_bringsTheBankBack()
    {
        Failures.Arm(BankFailure.Timeout, new FailureSettings(null, null, 3_600));
        var id = Guid.CreateVersion7();
        (await CaptureAsync(50_000, id)).ShouldBeOfType<ProviderOperationResult.Unknown>();
        Failures.Armed.ShouldContainKey("Timeout");

        Failures.Clear();

        (await Gateway.GetOperationAsync(id, CancellationToken)).ShouldBeOfType<ProviderOperationResult.Confirmed>();
    }

    [Fact]
    public async Task RejectCapture_armed_refusesOneCaptureForGood()
    {
        Failures.Arm(BankFailure.RejectCapture, new FailureSettings(null, null, null));
        var id = Guid.CreateVersion7();

        (await CaptureAsync(50_000, id)).ShouldBe(new ProviderOperationResult.Rejected("refused_by_bank"));
        (await CaptureAsync(50_000, id)).ShouldBe(new ProviderOperationResult.Rejected("refused_by_bank"));
        await ShouldHaveAsync(balance: 100_000, available: 50_000, holds: 1);

        (await CaptureAsync(50_000)).ShouldBeOfType<ProviderOperationResult.Confirmed>();
    }

    [Fact]
    public async Task RejectCapture_armed_waitsForCapture()
    {
        Failures.Arm(BankFailure.RejectCapture, new FailureSettings(null, null, null));

        (await Gateway.ReleaseAsync(Guid.CreateVersion7(), _hold, CancellationToken)).ShouldBeOfType<ProviderOperationResult.Confirmed>();

        Failures.Armed.ShouldContainKey("RejectCapture");
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(4, 4)]
    public async Task Slow_armed_performsAtOnceAndAnswersLater(int? seconds, int expected)
    {
        Failures.Arm(BankFailure.Slow, new FailureSettings(null, null, seconds));

        var capture = CaptureAsync(50_000);
        await Eventually(async () => (await GetAccountAsync(_account)).Balance == 50_000);
        await Task.Delay(200, CancellationToken);
        Clock.Advance(TimeSpan.FromSeconds(expected) - TimeSpan.FromMilliseconds(1));
        await Task.Delay(200, CancellationToken);
        capture.IsCompleted.ShouldBeFalse();
        Clock.Advance(TimeSpan.FromMilliseconds(1));

        (await capture).ShouldBeOfType<ProviderOperationResult.Confirmed>();
    }

    private static async Task Eventually(Func<Task<bool>> isTrue)
    {
        while (!await isTrue())
        {
            await Task.Delay(20, CancellationToken);
        }
    }

    private Task<ProviderOperationResult> CaptureAsync(long amount, Guid? id = null) =>
        Gateway.CaptureAsync(id ?? Guid.CreateVersion7(), _hold, new Money(amount, Currency.PLN), CancellationToken);

    private string Body(string type, long amount) => new JsonObject
    {
        ["type"] = type,
        ["holdId"] = _hold,
        ["amount"] = new JsonObject { ["minorUnits"] = amount, ["currency"] = "PLN" },
    }.ToJsonString();

    private async Task<HttpResponseMessage> PutAsync(Guid id, string body, string? key = ApiKey)
    {
        using var client = Bank.CreateClient();
        client.DefaultRequestHeaders.Authorization = key is null ? null : new AuthenticationHeaderValue("Bearer", key);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        return await client.PutAsync(new Uri($"/v1/operations/{id}", UriKind.Relative), content, CancellationToken);
    }

    private async Task ShouldHaveAsync(long balance, long available, int holds = 0)
    {
        var account = await GetAccountAsync(_account);
        (account.Balance, account.Available, account.Holds.Count).ShouldBe((balance, available, holds));
    }

    private async Task<(PaymentStatus Status, long? Paid)> LastPaymentAsync()
    {
        var payment = (await Payments.GetHistoryAsync(_account, CancellationToken)).ShouldHaveSingleItem();

        return (payment.Status, payment.PaidAmount);
    }
}
