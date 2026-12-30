using System.Net;
using CashBridge.SharedKernel.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Participants.Identity;

/// <summary>
/// Checks a password. Mistakes block the address where they were made and not the account, because the names of employees are
/// easy to guess and anybody could keep the owner out. See <see cref="SignInAttempts"/> for the limits.
/// </summary>
internal sealed class PasswordLogin(
    ParticipantsDbContext context, UserManager<IdentityUser<Guid>> users, IPasswordHasher<IdentityUser<Guid>> hasher, TimeProvider clock)
{
    private static string? _unknownUserHash;

    /// <summary>
    /// Returns null for an unknown user, a wrong password, and a blocked address. All three do the same work, so neither the
    /// answer nor its time tells them apart.
    /// </summary>
    public async Task<IdentityUser<Guid>?> FindAsync(string name, string password, IPAddress? address, CancellationToken cancellationToken)
    {
        var normalizedName = users.NormalizeName(name);
        var nameHash = SignInAttempts.HashOf(normalizedName);
        var from = ClientAddress.Of(address);
        var now = clock.GetUtcNow();

        // Attempts with the same name wait for each other, so each of them is counted, whether the user exists or not.
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(nameHash)})", cancellationToken);

        var user = await users.FindByNameAsync(name);
        var attempts = await context.SignInAttempts.SingleOrDefaultAsync(
            a => a.NameHash == nameHash && a.Address == from, cancellationToken);
        var isBlocked = attempts?.IsBlocked(now) == true
            || (attempts?.IsKnown(now) != true
                && await context.SignInAttempts.Where(a => a.NameHash == nameHash && a.FailuresEndAt > now)
                    .SumAsync(a => a.Failures, cancellationToken) >= SignInAttempts.MaxFailuresEverywhere);

        if (user is null || isBlocked)
        {
            _unknownUserHash ??= hasher.HashPassword(new(), Guid.NewGuid().ToString());
            hasher.VerifyHashedPassword(new(), _unknownUserHash, password);
            user = null;
        }
        else if (!await users.CheckPasswordAsync(user, password))
        {
            user = null;
        }

        if (!isBlocked)
        {
            if (attempts is null)
            {
                attempts = new SignInAttempts { NameHash = nameHash, Address = from };
                context.Add(attempts);
            }

            if (user is null)
            {
                attempts.Fail(now);
            }
            else
            {
                attempts.Succeed(now);
            }

            await context.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        return user;
    }
}
