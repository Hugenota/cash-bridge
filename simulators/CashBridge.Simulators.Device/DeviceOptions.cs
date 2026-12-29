using CashBridge.Simulators.Device.Cash;

namespace CashBridge.Simulators.Device;

/// <summary>The settings of the device, all read at the start, so a wrong one stops it and names itself.</summary>
/// <param name="CashBridge">The address of the API.</param>
/// <param name="DataDirectory">Where the journal, the private key and the simulated cassettes live. It must outlive the process.</param>
/// <param name="RegistrationCode">Used once. A new code in a registered device replaces its key.</param>
/// <param name="ListensToHub">Without the hub the device works the same, because it also asks on its own.</param>
/// <param name="Currency">The only currency of the notes.</param>
/// <param name="Cassettes">The notes after loading.</param>
/// <param name="MaxNotes">How many notes fit in the slot at once.</param>
/// <param name="QuickAmounts">Amounts offered on the first screen, when they can be paid out.</param>
/// <param name="TimePerNote">How long the simulated hardware needs for one note.</param>
internal sealed record DeviceOptions(
    Uri CashBridge,
    string DataDirectory,
    string? RegistrationCode,
    bool ListensToHub,
    string Currency,
    Notes Cassettes,
    int MaxNotes,
    IReadOnlyList<long> QuickAmounts,
    TimeSpan TimePerNote)
{
    /// <param name="configuration">The settings of the application.</param>
    /// <param name="isDevelopment">Allows plain http, and gives a default directory.</param>
    public static DeviceOptions Read(IConfiguration configuration, bool isDevelopment)
    {
        var cassettes = Required<Dictionary<string, int>>("Device:Cassettes")
            .Select(cassette => KeyValuePair.Create(long.TryParse(cassette.Key, out var denomination) ? denomination : 0, cassette.Value))
            .ToList();
        if (cassettes.Any(cassette => cassette.Key <= 0 || cassette.Value is < 0 or > 10_000))
        {
            throw new InvalidOperationException("The setting 'Device:Cassettes' must give a number of notes (0 to 10000) for each denomination in minor units.");
        }

        return new DeviceOptions(
            Uri.TryCreate(Required<string>("CashBridge:BaseAddress"), UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || (isDevelopment && address.Scheme == Uri.UriSchemeHttp))
                ? address
                : throw new InvalidOperationException("The setting 'CashBridge:BaseAddress' must be an absolute https address (http only in Development)."),
            // Never inside the repository, because the directory holds the private key.
            isDevelopment && string.IsNullOrEmpty(configuration["Device:DataDirectory"])
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cashbridge-device")
                : Required<string>("Device:DataDirectory"),
            configuration["Device:RegistrationCode"] is { Length: > 0 } code ? code : null,
            configuration.GetValue("Device:ListensToHub", true),
            Required<string>("Device:Currency"),
            new Notes(cassettes),
            configuration.GetValue("Device:MaxNotes", 40),
            Required<long[]>("Device:QuickAmounts"),
            TimeSpan.FromMilliseconds(configuration.GetValue("Device:MillisecondsPerNote", 250)));

        T Required<T>(string key) => configuration.GetSection(key).Get<T>() is { } value and not ""
            ? value
            : throw new InvalidOperationException($"The setting '{key}' is missing.");
    }
}
