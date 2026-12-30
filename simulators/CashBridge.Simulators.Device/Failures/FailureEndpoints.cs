namespace CashBridge.Simulators.Device.Failures;

/// <summary>Causes failures on purpose. Mapped only when the setting <see cref="Setting"/> says so, also in Development.</summary>
internal static class FailureEndpoints
{
    public const string Path = "/failures";
    public const string Setting = "Demo:Failures";

    private const int MaxSeconds = 24 * 60 * 60;

    public static void MapFailures(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, (DeviceFailures failures) => failures.Status);
        endpoints.MapPut(Path + "/{name}", (DeviceFailures failures, string name, long? amount, int? seconds) =>
        {
            // The parser would accept a number as well.
            if (!Enum.GetNames<DeviceFailure>().Contains(name) || amount <= 0 || seconds is <= 0 or > MaxSeconds)
            {
                return Results.BadRequest();
            }

            failures.Arm(Enum.Parse<DeviceFailure>(name), new FailureSettings(amount, seconds));

            return Results.Ok(failures.Status);
        });
        endpoints.MapDelete(Path, (DeviceFailures failures) =>
        {
            failures.Clear();

            return failures.Status;
        });
    }
}
