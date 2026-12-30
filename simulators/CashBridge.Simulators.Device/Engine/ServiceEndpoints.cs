using CashBridge.Simulators.Device.Journal;

namespace CashBridge.Simulators.Device.Engine;

/// <summary>Operates the device without its screen: for tests and for a person with curl. Mapped only in Development.</summary>
internal static class ServiceEndpoints
{
    public static void MapService(this IEndpointRouteBuilder endpoints)
    {
        var service = endpoints.MapGroup("/service");
        service.MapGet("", (AtmEngine engine) => Describe(engine.Current));
        service.MapGet("journal", (AtmEngine engine, long? before) => Results.Json(engine.ReadJournal(before, 50), JournalEntry.Json));
        service.MapGet("amounts/{amount:long}", (AtmEngine engine, long amount) => engine.Check(amount));
        service.MapPost("withdrawals/{amount:long}", async (AtmEngine engine, long amount, CancellationToken cancellationToken) =>
            (await engine.StartAsync(amount, cancellationToken)).ToString());
        service.MapPost("cancel", (AtmEngine engine, CancellationToken cancellationToken) => engine.CancelAsync(cancellationToken));
        service.MapPost("finish", (AtmEngine engine, CancellationToken cancellationToken) => engine.FinishAsync(cancellationToken));
        service.MapPost("registration/{code}", async (AtmEngine engine, string code, CancellationToken cancellationToken) =>
            await engine.RegisterAsync(code, cancellationToken) ?? "registered");
        service.MapPost("cash/load", (AtmEngine engine, CancellationToken cancellationToken) => engine.LoadCassettesAsync(cancellationToken));
        service.MapPost("cash/count", (AtmEngine engine, CancellationToken cancellationToken) => engine.CountCashAsync(cancellationToken));
    }

    private static object Describe(AtmView view) => new
    {
        screen = view.Screen.ToString(),
        reason = view.Reason?.ToString(),
        view.Amount,
        view.Dispensed,
        view.QrContent,
        view.ExpiresAt,
        view.TransactionId,
        view.CanCancel,
        view.IsReconnecting,
        view.OperatorName,
        view.Address,
        view.QuickAmounts,
        view.Cassettes,
    };
}
