namespace CashBridge.Simulators.Device.Failures;

/// <summary>Stands between the device and the network, so the rest of the device sees a real loss of the connection.</summary>
internal sealed class FailureHandler(DeviceFailures failures) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isResult = request.RequestUri!.AbsolutePath.EndsWith("/result", StringComparison.Ordinal);
        if (failures.IsDisconnected || (isResult && failures.AreResultsLate))
        {
            throw new HttpRequestException("A demonstration has cut the connection.");
        }

        if (!isResult || !failures.TakeDoubling())
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        using var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = new ByteArrayContent(body) };
        copy.Content.Headers.ContentType = request.Content.Headers.ContentType;
        var answers = await Task.WhenAll(base.SendAsync(request, cancellationToken), base.SendAsync(copy, cancellationToken));
        answers[1].Dispose();

        return answers[0];
    }
}
