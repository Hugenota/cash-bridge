using CashBridge.SharedKernel;

namespace CashBridge.Participants.Contracts;

public interface IParticipantDirectory
{
    /// <summary>Returns the current state from the database, or null when there is no such participant.</summary>
    Task<ParticipantInfo?> FindAsync(ParticipantId id, CancellationToken cancellationToken);
}
