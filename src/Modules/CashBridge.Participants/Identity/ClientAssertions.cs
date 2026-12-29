using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;
using static OpenIddict.Server.OpenIddictServerHandlerFilters;

namespace CashBridge.Participants.Identity;

/// <summary>
/// What OpenIddict does not check in a signed proof of a client (private_key_jwt). It has already checked the signature,
/// the type, the issuer, the subject, the audience and the end of validity.
/// </summary>
internal static class ClientAssertions
{
    /// <summary>A longer validity only helps a thief, and makes the platform remember the proof for longer.</summary>
    private static readonly TimeSpan MaxValidity = TimeSpan.FromMinutes(10);

    public sealed class OnlyES256 : IOpenIddictServerHandler<ValidateTokenContext>
    {
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<ValidateTokenContext>()
                .UseSingletonHandler<OnlyES256>()
                .SetOrder(OpenIddictServerHandlers.Protection.ResolveTokenValidationParameters.Descriptor.Order + 1)
                .Build();

        public ValueTask HandleAsync(ValidateTokenContext context)
        {
            if (context.ValidTokenTypes.Contains(TokenTypeIdentifiers.Private.ClientAssertion))
            {
                context.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256];
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Issues a token either before a change of the client or after it, never in the middle. A change waits for this
    /// transaction and then ends its token as well. Afterwards the key that signed the proof is no longer accepted.
    /// </summary>
    public sealed class OnlyOnceAndWithCurrentKey(
        ParticipantsDbContext database, IOpenIddictApplicationManager clients, TimeProvider clock) : IOpenIddictServerHandler<ProcessAuthenticationContext>
    {
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessAuthenticationContext>()
                .AddFilter<RequireClientAssertionPrincipal>()
                .UseScopedHandler<OnlyOnceAndWithCurrentKey>()
                .SetOrder(OpenIddictServerHandlers.ValidateClientAssertionIssuer.Descriptor.Order + 1)
                .Build();

        public async ValueTask HandleAsync(ProcessAuthenticationContext context)
        {
            var assertion = context.ClientAssertionPrincipal!;
            var clientId = assertion.GetClaim(Claims.Issuer)!;
            var expiresAt = assertion.GetExpirationDate()!.Value;
            if (assertion.GetClaim(Claims.JwtId) is not { Length: > 0 and <= UsedClientAssertion.MaxJtiLength } jti)
            {
                context.Reject(Errors.InvalidClient, $"The client assertion needs a 'jti' of at most {UsedClientAssertion.MaxJtiLength} characters.");
            }
            else if (expiresAt > clock.GetUtcNow() + MaxValidity)
            {
                context.Reject(Errors.InvalidClient, $"The client assertion must expire within {MaxValidity.TotalMinutes} minutes.");
            }
            else if (!await IsCurrentAsync(clientId, context.CancellationToken))
            {
                context.Reject(Errors.InvalidClient, "The client has just been changed.");
            }
            else if (await database.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO participants.used_client_assertions (client_id, jti, expires_at) VALUES ({clientId}, {jti}, {expiresAt})
                ON CONFLICT DO NOTHING
                """,
                context.CancellationToken) == 0)
            {
                context.Reject(Errors.InvalidClient, "The client assertion has already been used.");
            }
        }

        /// <summary>Compares the client whose key verified the signature with the one in the database, and locks it.</summary>
        private async Task<bool> IsCurrentAsync(string clientId, CancellationToken cancellationToken)
        {
            var verified = (OpenIddictEntityFrameworkCoreApplication<Guid>?)await clients.FindByClientIdAsync(clientId, cancellationToken);
            // Ends in SaveBeforeAnswer. When the request fails earlier, it is rolled back together with the context.
            await database.Database.BeginTransactionAsync(cancellationToken);
            var current = await database.Database
                .SqlQuery<string>($"SELECT concurrency_token AS \"Value\" FROM participants.oauth_clients WHERE client_id = {clientId} FOR SHARE")
                .ToListAsync(cancellationToken);

            return verified is not null && current is [var version] && version == verified.ConcurrencyToken;
        }
    }

    /// <summary>The client may use its token at once, so everything must be saved before the answer leaves.</summary>
    public sealed class SaveBeforeAnswer(ParticipantsDbContext database) : IOpenIddictServerHandler<ApplyTokenResponseContext>
    {
        public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
            OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyTokenResponseContext>()
                .UseScopedHandler<SaveBeforeAnswer>()
                .SetOrder(int.MinValue)
                .Build();

        public async ValueTask HandleAsync(ApplyTokenResponseContext context)
        {
            if (database.Database.CurrentTransaction is { } transaction)
            {
                await transaction.CommitAsync(context.CancellationToken);
            }
        }
    }
}
