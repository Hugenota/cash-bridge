using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants.Identity;

/// <summary>
/// Makes the database match the configuration before the API accepts requests. The configuration is the complete list of
/// clients and employees: a changed secret or role ends the tokens issued before, and whoever is no longer listed loses
/// access. Participants themselves stay, because transactions refer to them.
/// </summary>
internal sealed class IdentitySeeder(IServiceScopeFactory scopes, IdentitySettings settings, TimeProvider clock) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var run = new Run(
            services.GetRequiredService<ParticipantsDbContext>(),
            services.GetRequiredService<IOpenIddictApplicationManager>(),
            services.GetRequiredService<IOpenIddictTokenManager>(),
            services.GetRequiredService<UserManager<IdentityUser<Guid>>>(),
            services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
            clock);

        await run.ApplyAsync(settings, cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private sealed class Run(
        ParticipantsDbContext context,
        IOpenIddictApplicationManager clients,
        IOpenIddictTokenManager tokens,
        UserManager<IdentityUser<Guid>> users,
        RoleManager<IdentityRole<Guid>> roles,
        TimeProvider clock)
    {
        public async Task ApplyAsync(IdentitySettings settings, CancellationToken cancellationToken)
        {
            // One transaction and one instance at a time, so instances starting together do not collide.
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await context.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext('participants.identity'))", cancellationToken);

            await RemoveClientsAsync(settings, cancellationToken);
            await ApplyParticipantsAsync(settings.Participants, cancellationToken);
            await ApplyClientAsync(BackOfficeClient(settings.BackOffice), cancellationToken);
            await ApplyUsersAsync(settings.Users, cancellationToken);

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        private async Task RemoveClientsAsync(IdentitySettings settings, CancellationToken cancellationToken)
        {
            var expected = settings.Participants.ToDictionary(participant => participant.Id, participant => participant.Client?.Id);
            foreach (var participant in await context.Participants.Where(p => p.ClientId != null).ToListAsync(cancellationToken))
            {
                var clientId = participant.ClientId!;
                if (expected.GetValueOrDefault(participant.Id) == clientId)
                {
                    continue;
                }

                if (await clients.FindByClientIdAsync(clientId, cancellationToken) is { } client)
                {
                    // Also deletes the tokens of the client.
                    await clients.DeleteAsync(client, cancellationToken);
                }

                participant.ClientId = null;
                Record("client.removed", clientId);
            }

            // Frees the identifiers, so another participant can take one over.
            await context.SaveChangesAsync(cancellationToken);
        }

        private async Task ApplyParticipantsAsync(IReadOnlyList<ParticipantSettings> participants, CancellationToken cancellationToken)
        {
            foreach (var expected in participants)
            {
                var participant = await context.Participants.FindAsync([expected.Id], cancellationToken);
                if (participant is null)
                {
                    participant = new Participant(expected.Id, expected.Name, expected.Type);
                    context.Add(participant);
                    Record("participant.created", expected.Id.Value.ToString());
                }

                if (participant.Type != expected.Type)
                {
                    throw new InvalidOperationException(
                        $"'Participants:{expected.Id.Value}:Type' differs from the database. A participant cannot change its type.");
                }

                if (participant.Name != expected.Name)
                {
                    participant.Name = expected.Name;
                    Record("participant.renamed", expected.Id.Value.ToString());
                }

                participant.ClientId = expected.Client?.Id;
                if (expected.Client is { } client)
                {
                    await ApplyClientAsync(PartnerClient(client), cancellationToken);
                }
            }
        }

        private async Task ApplyClientAsync(OpenIddictApplicationDescriptor expected, CancellationToken cancellationToken)
        {
            var clientId = expected.ClientId!;
            if (await clients.FindByClientIdAsync(clientId, cancellationToken) is not { } client)
            {
                await clients.CreateAsync(expected, cancellationToken);
                Record("client.created", clientId);

                return;
            }

            if (!await clients.ValidateClientSecretAsync(client, expected.ClientSecret!, cancellationToken))
            {
                await clients.UpdateAsync(client, expected, cancellationToken);
                await tokens.RevokeByApplicationIdAsync((await clients.GetIdAsync(client, cancellationToken))!, cancellationToken);
                Record("client.secret_changed", clientId);
            }
            else if (!(await clients.GetRedirectUrisAsync(client, cancellationToken))
                .SequenceEqual(expected.RedirectUris.Select(address => address.AbsoluteUri), StringComparer.Ordinal))
            {
                await clients.UpdateAsync(client, expected, cancellationToken);
                Record("client.address_changed", clientId);
            }
        }

        private async Task ApplyUsersAsync(IReadOnlyList<UserSettings> expectedUsers, CancellationToken cancellationToken)
        {
            foreach (var role in Enum.GetNames<StaffRole>())
            {
                if (!await roles.RoleExistsAsync(role))
                {
                    Check(await roles.CreateAsync(new IdentityRole<Guid>(role) { Id = Guid.CreateVersion7() }));
                }
            }

            foreach (var expected in expectedUsers)
            {
                await ApplyUserAsync(expected, cancellationToken);
            }

            var names = expectedUsers.Select(user => users.NormalizeName(user.Name)).ToList();
            foreach (var user in await context.Users.Where(u => !names.Contains(u.NormalizedUserName!)).ToListAsync(cancellationToken))
            {
                await tokens.RevokeBySubjectAsync(user.Id.ToString(), cancellationToken);
                Check(await users.DeleteAsync(user));
                Record("user.removed", user.UserName!);
            }
        }

        private async Task ApplyUserAsync(UserSettings expected, CancellationToken cancellationToken)
        {
            var role = expected.Role.ToString();
            if (await users.FindByNameAsync(expected.Name) is not { } user)
            {
                user = new IdentityUser<Guid>(expected.Name) { Id = Guid.CreateVersion7() };
                Check(await users.CreateAsync(user, expected.Password));
                Check(await users.AddToRoleAsync(user, role));
                Record("user.created", expected.Name);

                return;
            }

            var passwordChanged = !await users.CheckPasswordAsync(user, expected.Password);
            if (passwordChanged)
            {
                Check(await users.RemovePasswordAsync(user));
                Check(await users.AddPasswordAsync(user, expected.Password));
                Record("user.password_changed", expected.Name);
            }

            var currentRoles = await users.GetRolesAsync(user);
            var roleChanged = currentRoles is not [var current] || current != role;
            if (roleChanged)
            {
                Check(await users.RemoveFromRolesAsync(user, currentRoles));
                Check(await users.AddToRoleAsync(user, role));
                // Ends the session of the login page. A new password does it on its own.
                Check(await users.UpdateSecurityStampAsync(user));
                Record("user.role_changed", expected.Name);
            }

            if (passwordChanged || roleChanged)
            {
                await tokens.RevokeBySubjectAsync(user.Id.ToString(), cancellationToken);
            }
        }

        private void Record(string action, string target) =>
            context.Add(new AdminAction(clock.GetUtcNow(), AdminAction.Configuration, action, target));

        private static OpenIddictApplicationDescriptor PartnerClient(ClientSettings client) => new()
        {
            ClientId = client.Id,
            ClientSecret = client.Secret,
            ClientType = ClientTypes.Confidential,
            Permissions =
            {
                Permissions.Endpoints.Token,
                Permissions.GrantTypes.ClientCredentials,
                Permissions.Prefixes.Scope + AccessScopes.PartnerTransactions,
            },
        };

        // The paths are the defaults of the OpenID Connect handler in ASP.NET Core.
        private static OpenIddictApplicationDescriptor BackOfficeClient(BackOfficeSettings backOffice) => new()
        {
            ClientId = BackOfficeSettings.ClientId,
            ClientSecret = backOffice.ClientSecret,
            ClientType = ClientTypes.Confidential,
            ConsentType = ConsentTypes.Implicit,
            RedirectUris = { new Uri(backOffice.Address, "signin-oidc") },
            PostLogoutRedirectUris = { new Uri(backOffice.Address, "signout-callback-oidc") },
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.EndSession,
                Permissions.Endpoints.Token,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.GrantTypes.RefreshToken,
                Permissions.ResponseTypes.Code,
                Permissions.Prefixes.Scope + AccessScopes.Admin,
            },
            Requirements = { Requirements.Features.ProofKeyForCodeExchange },
        };

        private static void Check(IdentityResult result)
        {
            if (!result.Succeeded)
            {
                throw new InvalidOperationException(
                    $"An employee from 'Identity:Users' was refused: {string.Join(", ", result.Errors.Select(error => error.Code))}.");
            }
        }
    }
}
