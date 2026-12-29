using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Participants.Identity;

/// <summary>Checks a password. After five mistakes the account is locked for 15 minutes.</summary>
internal sealed class PasswordLogin(
    ParticipantsDbContext context, UserManager<IdentityUser<Guid>> users, IPasswordHasher<IdentityUser<Guid>> hasher)
{
    private static string? _unknownUserHash;

    /// <summary>Returns null for an unknown user, a wrong password, and a locked account, so nobody can tell them apart.</summary>
    public async Task<IdentityUser<Guid>?> FindAsync(string name, string password, CancellationToken cancellationToken)
    {
        var normalizedName = users.NormalizeName(name);

        // The lock on the row makes attempts sent together wait, so each of them is counted.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var user = await context.Users
            .FromSql($"SELECT * FROM participants.users WHERE normalized_user_name = {normalizedName} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);

        if (user is null || await users.IsLockedOutAsync(user))
        {
            // Takes as long as checking a real password, so the time of the answer says nothing either.
            _unknownUserHash ??= hasher.HashPassword(new(), Guid.NewGuid().ToString());
            hasher.VerifyHashedPassword(new(), _unknownUserHash, password);

            return null;
        }

        var correct = await users.CheckPasswordAsync(user, password);
        var saved = correct ? await users.ResetAccessFailedCountAsync(user) : await users.AccessFailedAsync(user);
        await transaction.CommitAsync(cancellationToken);

        return correct && saved.Succeeded ? user : null;
    }
}
