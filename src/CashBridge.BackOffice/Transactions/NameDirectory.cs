using CashBridge.BackOffice.Platform;

namespace CashBridge.BackOffice.Transactions;

/// <summary>Turns the identifiers in transactions into the names of ATMs, operators and banks.</summary>
public sealed class NameDirectory(IReadOnlyList<Device> devices, IReadOnlyList<Participant> participants)
{
    private readonly Dictionary<Guid, Device> _devices = devices.ToDictionary(device => device.Id);
    private readonly Dictionary<Guid, Participant> _participants = participants.ToDictionary(participant => participant.Id);

    public IReadOnlyList<Participant> Banks { get; } = InOrder(participants, "Provider");

    public IReadOnlyList<Participant> Operators { get; } = InOrder(participants, "Operator");

    internal static async Task<NameDirectory> LoadAsync(AdminApi api, CancellationToken cancellationToken)
    {
        var devices = api.GetDevicesAsync(cancellationToken);
        var participants = api.GetParticipantsAsync(cancellationToken);
        await Task.WhenAll(devices, participants);

        return new NameDirectory(await devices, await participants);
    }

    public IReadOnlyList<Device> AtmsOf(Guid operatorId) =>
        [.. devices.Where(device => device.OperatorId == operatorId).OrderBy(device => device.Address, StringComparer.CurrentCulture)];

    public bool Knows(TransactionItem transaction) =>
        _devices.ContainsKey(transaction.DeviceId) && _participants.ContainsKey(transaction.ProviderId);

    /// <summary>The address is how people recognize an ATM. Without it there is still the identifier.</summary>
    public string AtmName(Guid deviceId) => _devices.TryGetValue(deviceId, out var device) ? device.Address : $"{deviceId}";

    /// <summary>Null when the ATM is not known.</summary>
    public string? OperatorName(Guid deviceId) =>
        _devices.TryGetValue(deviceId, out var device) ? ParticipantName(device.OperatorId) : null;

    public string ParticipantName(Guid id) => _participants.TryGetValue(id, out var participant) ? participant.Name : $"{id}";

    /// <summary>The name of the participant that uses this client of the API, or the identifier of the client.</summary>
    public string ClientName(string clientId) =>
        participants.FirstOrDefault(participant => participant.ClientId == clientId)?.Name ?? clientId;

    private static List<Participant> InOrder(IEnumerable<Participant> participants, string type) =>
        [.. participants.Where(participant => participant.Type == type).OrderBy(participant => participant.Name, StringComparer.CurrentCulture)];
}
