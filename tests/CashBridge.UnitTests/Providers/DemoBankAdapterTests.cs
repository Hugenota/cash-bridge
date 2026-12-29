using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using CashBridge.Providers;
using CashBridge.Providers.Contracts;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;

namespace CashBridge.UnitTests.Providers;

public sealed class DemoBankAdapterTests : ProviderGatewayContractTests, IDisposable
{
    private const string ApiKey = "demo-bank-test-key";
    private static readonly ParticipantId Bank = ParticipantId.New();

    private readonly DemoBankStub _stub = new();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly ServiceProvider _services;

    public DemoBankAdapterTests()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Providers:{Bank.Value}:Adapter"] = "DemoBank",
            [$"Providers:{Bank.Value}:BaseAddress"] = "http://bank.test",
            [$"Providers:{Bank.Value}:ApiKey"] = ApiKey,
        }).Build();
        _services = new ServiceCollection()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs))
            .AddSingleton<TimeProvider>(_stub.Clock)
            .AddProvidersModule(configuration, new HostingEnvironment { EnvironmentName = "Development" })
            .AddHttpClient($"provider-{Bank.Value}").ConfigurePrimaryHttpMessageHandler(() => _stub).Services
            .BuildServiceProvider();
        Gateway = _services.GetRequiredService<IProviderGatewayRegistry>().Find(Bank).Value;
    }

    protected override ProviderStub Stub => _stub;

    protected override IProviderGateway Gateway { get; }

    [Fact]
    public async Task Request_sent_authenticatesWithTheConfiguredKey()
    {
        await CaptureAsync();

        _stub.LastRequest!.Headers.Authorization!.ToString().ShouldBe($"Bearer {ApiKey}");
        _stub.LastRequest.RequestUri!.Host.ShouldBe("bank.test");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task OtherStatus_received_isUnknown(HttpStatusCode status)
    {
        _stub.Answer = _ => new HttpResponseMessage(status);

        (await CaptureAsync()).ShouldBe(ProviderOperationResult.Unknown.Instance);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"pending","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"completed"}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"completed","amount":{"minorUnits":50000,"currency":"USD"}}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"completed","amount":{"minorUnits":49999,"currency":"PLN"}}""")]
    [InlineData("""{"operationId":"{id}","type":"release","holdId":"secret-hold","status":"completed"}""")]
    [InlineData("""{"operationId":"{id}","type":"refund","holdId":"secret-hold","status":"completed","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"rejected"}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"rejected","code":"Not a code"}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","status":"completed","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"other","status":"completed","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationId":"019b0000-0000-7000-8000-000000000000","type":"capture","holdId":"secret-hold","status":"completed","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    [InlineData("""{"operationId":"{id}","type":"capture","holdId":"secret-hold","status":"completed","code":"hold_expired","amount":{"minorUnits":50000,"currency":"PLN"}}""")]
    public async Task ResultOutsideTheContract_received_isUnknown(string body)
    {
        var operationId = Guid.CreateVersion7();
        var answer = body.Replace("{id}", operationId.ToString(), StringComparison.Ordinal);
        _stub.Answer = _ => new HttpResponseMessage { Content = new StringContent(answer, Encoding.UTF8, "application/json") };

        (await CaptureAsync(operationId)).ShouldBe(ProviderOperationResult.Unknown.Instance);
    }

    [Theory]
    [InlineData("hold_released", true)]
    [InlineData("hold_expired", true)]
    [InlineData("hold_not_found", true)]
    [InlineData("hold_captured", false)]
    public async Task Release_refused_isConfirmedOnlyWhenNoFundsAreHeldOrTaken(string code, bool confirmed)
    {
        _stub.RefuseWith(code);

        var result = await Gateway.ReleaseAsync(Guid.CreateVersion7(), "hold-1", TestContext.Current.CancellationToken);

        result.ShouldBe(confirmed ? new ProviderOperationResult.Confirmed(null) : new ProviderOperationResult.Rejected(code));
    }

    [Fact]
    public async Task UnknownResult_logged_namesTheOperationWithoutSecrets()
    {
        var operationId = Guid.CreateVersion7();
        _stub.AlwaysReply(StubReply.ServerError);

        await CaptureAsync(operationId);

        _logs.Messages.ShouldContain(message => message.Contains(operationId.ToString()) && message.Contains("502"));
        _logs.Messages.ShouldAllBe(message => !message.Contains(ApiKey) && !message.Contains("secret-hold"));
    }

    public void Dispose()
    {
        _services.Dispose();
        _stub.Dispose();
        _logs.Dispose();
    }

    private Task<ProviderOperationResult> CaptureAsync(Guid? operationId = null) => Gateway.CaptureAsync(
        operationId ?? Guid.CreateVersion7(), "secret-hold", new Money(50_000, Currency.PLN), TestContext.Current.CancellationToken);

    /// <summary>Speaks the protocol of the demo bank, written from its description and not from the adapter.</summary>
    private sealed class DemoBankStub : ProviderStub
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        /// <summary>Replaces the whole provider with a fixed answer.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage>? Answer { get; set; }

        protected override string HoldMissingCode => "hold_not_found";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;

            return Answer is null ? base.SendAsync(request, cancellationToken) : Task.FromResult(Answer(request));
        }

        protected override async Task<StubOperation?> ReadOperationAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Put)
            {
                return null;
            }

            var body = (await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
            var type = Enum.Parse<OperationType>((string)body["type"]!, ignoreCase: true);
            var reference = (string)body[type == OperationType.Credit ? "accountId" : "holdId"]!;
            Money? amount = body["amount"] is { } value
                ? new Money((long)value["minorUnits"]!, Currency.FromCode((string?)value["currency"]).Value)
                : null;

            return new StubOperation(ReadQueriedId(request), type, reference, amount);
        }

        protected override Guid ReadQueriedId(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            path.ShouldStartWith("/v1/operations/");

            return Guid.Parse(path["/v1/operations/".Length..]);
        }

        protected override HttpResponseMessage WriteResult(StubOperation operation, string? refusalCode) => new()
        {
            Content = JsonContent.Create(new
            {
                operationId = operation.Id,
#pragma warning disable CA1308 // The protocol uses lower case.
                type = operation.Type.ToString().ToLowerInvariant(),
#pragma warning restore CA1308
                status = refusalCode is null ? "completed" : "rejected",
                code = refusalCode,
                holdId = operation.Type == OperationType.Credit ? null : operation.Reference,
                accountId = operation.Type == OperationType.Credit ? operation.Reference : null,
                amount = operation.Amount is { } amount
                    ? new { minorUnits = amount.MinorUnits, currency = amount.Currency.Code }
                    : null,
            }),
        };

        protected override HttpResponseMessage WriteNotFound() => new(HttpStatusCode.NotFound);

        protected override HttpResponseMessage WriteIdReused() => new(HttpStatusCode.Conflict);
    }
}
