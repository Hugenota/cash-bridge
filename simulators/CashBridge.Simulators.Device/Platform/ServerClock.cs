namespace CashBridge.Simulators.Device.Platform;

/// <summary>
/// The time of the server, learned from the Date header of its answers. A device with a wrong clock can still sign valid
/// proofs and respect deadlines.
/// </summary>
internal sealed class ServerClock(TimeProvider clock)
{
    /// <summary>The header has whole seconds and travels some time, so a small difference means nothing.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    private long _offset;

    public DateTimeOffset Now => clock.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offset));

    /// <summary>Converts a time of the server to the clock of this device, for counting down on the screen.</summary>
    public DateTimeOffset ToLocal(DateTimeOffset time) => time - TimeSpan.FromTicks(Interlocked.Read(ref _offset));

    public void Learn(DateTimeOffset serverTime)
    {
        var offset = serverTime - clock.GetUtcNow();
        Interlocked.Exchange(ref _offset, offset.Duration() > Tolerance ? offset.Ticks : 0);
    }
}

internal sealed class ServerClockHandler(ServerClock clock) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.Date is { } date)
        {
            clock.Learn(date);
        }

        return response;
    }
}
