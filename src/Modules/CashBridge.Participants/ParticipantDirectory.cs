using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Participants;

internal sealed class ParticipantDirectory(ParticipantsDbContext context) : IParticipantDirectory
{
    public Task<ParticipantInfo?> FindAsync(ParticipantId id, CancellationToken cancellationToken) =>
        context.Participants
            .Where(participant => participant.Id == id)
            .Select(participant => new ParticipantInfo(participant.Id, participant.Name, participant.Type, participant.IsActive))
            .SingleOrDefaultAsync(cancellationToken);
}
