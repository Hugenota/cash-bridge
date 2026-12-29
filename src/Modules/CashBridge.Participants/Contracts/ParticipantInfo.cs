using CashBridge.SharedKernel;

namespace CashBridge.Participants.Contracts;

public enum ParticipantType
{
    /// <summary>Owns devices and the cash in them.</summary>
    Operator,

    /// <summary>Holds the funds of customers: a bank or a wallet.</summary>
    Provider,
}

/// <summary>
/// What other modules may know about a participant. A participant that is not active starts nothing new, but may finish
/// what it has already started.
/// </summary>
public sealed record ParticipantInfo(ParticipantId Id, string Name, ParticipantType Type, bool IsActive);
