using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CashBridge.IntegrationTests.Providers;

internal enum BankFault
{
    None,
    DropBeforeExecution,
    DropAfterExecution,
    HangAfterExecution,
    TruncateAnswer,
    ServerErrorAfterExecution,
    Unauthorized,
}

/// <summary>
/// A bank on a real socket, written from the protocol description and not from the adapter.
/// It remembers operations, rejects an identifier reused with other content, and fails on demand.
/// </summary>
internal sealed class DemoBankServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<BankFault> _faults = new();
    private readonly Dictionary<string, (string Request, string Answer)> _operations = [];
    private readonly Lock _lock = new();

    private DemoBankServer(WebApplication app) => _app = app;

    public Uri Address => new(_app.Urls.Single());

    /// <summary>Received requests, for example "PUT /v1/operations".</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Movements that really happened, for example "capture hold-1 500 PLN".</summary>
    public ConcurrentQueue<string> Movements { get; } = new();

    public SemaphoreSlim Hanging { get; } = new(0);

    public BankFault Always { get; set; }

    /// <summary>The code with which the bank refuses new operations, for example because a hold has ended.</summary>
    public string? Refusal { get; set; }

    public static async Task<DemoBankServer> StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.Zero);
        var app = builder.Build();
        var bank = new DemoBankServer(app);
        app.Run(bank.HandleAsync);
        await app.StartAsync(cancellationToken);

        return bank;
    }

    public void FailNext(params BankFault[] faults) => Array.ForEach(faults, _faults.Enqueue);

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        var id = path[(path.LastIndexOf('/') + 1)..];
        Requests.Enqueue($"{context.Request.Method} {path[..^(id.Length + 1)]}");
        var fault = _faults.TryDequeue(out var next) ? next : Always;
        if (fault == BankFault.DropBeforeExecution)
        {
            context.Abort();
            return;
        }

        if (fault == BankFault.Unauthorized)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var reader = new StreamReader(context.Request.Body);
        var (status, answer) = context.Request.Method == HttpMethods.Put
            ? Execute(id, await reader.ReadToEndAsync(context.RequestAborted))
            : Query(id);
        var body = Encoding.UTF8.GetBytes(answer);

        switch (fault)
        {
            case BankFault.DropAfterExecution:
                context.Abort();
                return;
            case BankFault.HangAfterExecution:
                Hanging.Release();
                await Task.Delay(Timeout.Infinite, context.RequestAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            case BankFault.ServerErrorAfterExecution:
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            case BankFault.TruncateAnswer:
                context.Response.ContentLength = body.Length;
                await context.Response.Body.WriteAsync(body.AsMemory(0, body.Length / 2), context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                context.Abort();
                return;
        }

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    private (int Status, string Answer) Query(string id)
    {
        lock (_lock)
        {
            return _operations.TryGetValue(id, out var operation) ? (200, operation.Answer) : (404, "");
        }
    }

    private (int Status, string Answer) Execute(string id, string request)
    {
        lock (_lock)
        {
            if (_operations.TryGetValue(id, out var known))
            {
                return known.Request == request ? (200, known.Answer) : (409, "");
            }

            using var json = JsonDocument.Parse(request);
            var type = json.RootElement.GetProperty("type").GetString();
            var target = json.RootElement.GetProperty(type == "credit" ? "accountId" : "holdId").GetString();
            var amount = type == "release" ? "null" : json.RootElement.GetProperty("amount").GetRawText();
            var answer = $$"""{"operationId":"{{id}}","type":"{{type}}","{{(type == "credit" ? "accountId" : "holdId")}}":"{{target}}","status":"completed","code":null,"amount":{{amount}}}""";
            if (Refusal is { } code)
            {
                answer = answer.Replace("\"completed\",\"code\":null", $"\"rejected\",\"code\":\"{code}\"", StringComparison.Ordinal);
                _operations[id] = (request, answer);

                return (200, answer);
            }

            var moved = type == "release"
                ? ""
                : $" {json.RootElement.GetProperty("amount").GetProperty("minorUnits")} {json.RootElement.GetProperty("amount").GetProperty("currency")}";
            Movements.Enqueue($"{type} {target}{moved}");
            _operations[id] = (request, answer);

            return (200, answer);
        }
    }
}
