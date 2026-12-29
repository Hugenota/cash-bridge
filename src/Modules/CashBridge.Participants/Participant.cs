using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;

namespace CashBridge.Participants;

/// <summary>An operator or a provider. It is never deleted, because transactions refer to it.</summary>
internal sealed class Participant(ParticipantId id, string name, ParticipantType type)
{
    public ParticipantId Id { get; private init; } = id;

    public string Name { get; set; } = name;

    public ParticipantType Type { get; private init; } = type;

    /// <summary>The OAuth client of the participant. Null when it has no access to the API.</summary>
    public string? ClientId { get; set; }

    public bool IsActive { get; private set; } = true;

    /// <summary>Returns false when nothing changed.</summary>
    public bool SetActive(bool active)
    {
        if (IsActive == active)
        {
            return false;
        }

        IsActive = active;

        return true;
    }
}
