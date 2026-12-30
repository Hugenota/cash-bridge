namespace CashBridge.Simulators.Provider.Failures;

/// <summary>Causes failures on purpose. Mapped only when the setting <see cref="Setting"/> says so, also in Development.</summary>
internal static class FailureEndpoints
{
    public const string Path = "/failures";
    public const string Setting = "Demo:Failures";

    private const int MaxSeconds = 60 * 60;

    public static void MapFailures(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Path, (BankFailures failures) => failures.Armed);
        endpoints.MapPut(Path + "/{name}", (BankFailures failures, string name, bool? performed, bool? newKey, int? seconds) =>
        {
            // The parser would accept a number as well.
            if (!Enum.GetNames<BankFailure>().Contains(name) || seconds is <= 0 or > MaxSeconds)
            {
                return Results.BadRequest();
            }

            failures.Arm(Enum.Parse<BankFailure>(name), new FailureSettings(performed, newKey, seconds));

            return Results.Ok(failures.Armed);
        });
        endpoints.MapDelete(Path, (BankFailures failures) =>
        {
            failures.Clear();

            return failures.Armed;
        });
    }
}
