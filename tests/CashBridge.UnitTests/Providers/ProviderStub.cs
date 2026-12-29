using System.Collections.Concurrent;
using CashBridge.SharedKernel;
using Microsoft.Extensions.Time.Testing;

namespace CashBridge.UnitTests.Providers;

public enum OperationType
{
    Capture,
    Release,
    Credit,
}

public enum StubCall
{
    Send,
    Query,
}

public enum StubReply
{
    ServerError,
    ConnectionLost,
    Unreadable,
    NoReply,
}

/// <summary>One operation. The reference names the hold or the destination account.</summary>
public sealed record StubOperation(Guid Id, OperationType Type, string Reference, Money? Amount);

/// <summary>
/// A provider in memory, reached at the HTTP level, so the real client pipeline is tested.
/// Derived classes only translate between HTTP and the operations below.
/// </summary>
public abstract class ProviderStub : HttpMessageHandler
{
    private readonly ConcurrentDictionary<Guid, (StubOperation Operation, string? RefusalCode)> _operations = new();
    private string? _refusalCode;
    private StubReply? _reply;
    private bool _performs = true;
    private bool _onlyOnce;
    private bool _holdsLost;

    public FakeTimeProvider Clock { get; } = new();

    public List<StubCall> Calls { get; } = [];

    public IReadOnlyList<StubOperation> Performed =>
        [.. _operations.Values.Where(entry => entry.RefusalCode is null).Select(entry => entry.Operation)];

    public void RefuseWith(string? code) => _refusalCode = code;

    public void LoseHolds() => _holdsLost = true;

    public void PerformButReply(StubReply reply) => (_reply, _performs, _onlyOnce) = (reply, true, true);

    public void IgnoreAndReply(StubReply reply) => (_reply, _performs, _onlyOnce) = (reply, false, true);

    public void AlwaysReply(StubReply reply) => (_reply, _performs, _onlyOnce) = (reply, false, false);

    public void Recover() => (_reply, _performs) = (null, true);

    /// <summary>Moves the clock whenever the stub keeps the caller waiting, so a timeout needs no real time.</summary>
    public async Task<T> RunAsync<T>(Task<T> operation)
    {
        while (await Task.WhenAny(operation, _waiting.WaitAsync(TestContext.Current.CancellationToken)) != operation)
        {
            Clock.Advance(TimeSpan.FromSeconds(30));
        }

        return await operation;
    }

    private readonly SemaphoreSlim _waiting = new(0);

    protected abstract Task<StubOperation?> ReadOperationAsync(HttpRequestMessage request, CancellationToken cancellationToken);

    protected abstract Guid ReadQueriedId(HttpRequestMessage request);

    protected abstract HttpResponseMessage WriteResult(StubOperation operation, string? refusalCode);

    protected abstract HttpResponseMessage WriteNotFound();

    protected abstract HttpResponseMessage WriteIdReused();

    protected abstract string HoldMissingCode { get; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var sent = await ReadOperationAsync(request, cancellationToken);
        Calls.Add(sent is null ? StubCall.Query : StubCall.Send);

        var reply = _reply;
        var performs = _performs;
        if (_onlyOnce)
        {
            Recover();
        }

        var response = sent is null ? Query(ReadQueriedId(request)) : performs ? Perform(sent) : WriteNotFound();

        switch (reply)
        {
            case StubReply.ServerError:
                return new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway);
            case StubReply.ConnectionLost:
                throw new HttpRequestException("The connection was reset.");
            case StubReply.Unreadable:
                return new HttpResponseMessage { Content = new StringContent("<html>Maintenance</html>") };
            case StubReply.NoReply:
                _waiting.Release();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                break;
        }

        return response;
    }

    private HttpResponseMessage Query(Guid id) =>
        _operations.TryGetValue(id, out var entry) ? WriteResult(entry.Operation, entry.RefusalCode) : WriteNotFound();

    private HttpResponseMessage Perform(StubOperation operation)
    {
        var refusal = _refusalCode ?? (_holdsLost && operation.Type != OperationType.Credit ? HoldMissingCode : null);
        var stored = _operations.GetOrAdd(operation.Id, (operation, refusal));

        return stored.Operation == operation ? WriteResult(stored.Operation, stored.RefusalCode) : WriteIdReused();
    }

    protected override void Dispose(bool disposing)
    {
        _waiting.Dispose();
        base.Dispose(disposing);
    }
}
