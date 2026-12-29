using System.Security.Claims;
using CashBridge.SharedKernel;

namespace CashBridge.Participants.Contracts;

public static class ParticipantClaims
{
    /// <summary>The name of the claim. Only the token endpoint sets it.</summary>
    public const string ParticipantId = "participant_id";

    /// <summary>
    /// Returns the participant that the caller belongs to. This is the only source of a participant's identity: never
    /// read it from a request.
    /// </summary>
    public static ParticipantId GetParticipantId(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return Guid.TryParse(user.FindFirst(ParticipantId)?.Value, out var id)
            ? new ParticipantId(id)
            : throw new InvalidOperationException("The caller is not a participant. The endpoint needs the policy of a partner.");
    }
}
