using System.Security.Cryptography;
using CashBridge.Participants.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace CashBridge.Participants.Identity;

internal sealed class DeviceClients(
    ParticipantsDbContext context, IOpenIddictApplicationManager clients, IOpenIddictTokenManager tokens) : IDeviceClients
{
    public async Task SetKeyAsync(DeviceId id, ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(publicKey.Span, out _);
        var descriptor = new OpenIddictApplicationDescriptor
        {
            ClientId = id.Value.ToString(),
            ClientType = ClientTypes.Confidential,
            JsonWebKeySet = new JsonWebKeySet { Keys = { JsonWebKeyConverter.ConvertFromECDsaSecurityKey(new ECDsaSecurityKey(key)) } },
            Permissions =
            {
                Permissions.Endpoints.Token,
                Permissions.GrantTypes.ClientCredentials,
                Permissions.Prefixes.Scope + AccessScopes.DeviceOperate,
            },
        };

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await clients.FindByClientIdAsync(descriptor.ClientId, cancellationToken) is { } client)
        {
            await clients.UpdateAsync(client, descriptor, cancellationToken);
            // The update has waited for tokens that were being issued, so they are here too, see ClientAssertions.
            await tokens.RevokeByApplicationIdAsync((await clients.GetIdAsync(client, cancellationToken))!, cancellationToken);
        }
        else
        {
            await clients.CreateAsync(descriptor, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveAsync(DeviceId id, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        // Tokens that are being issued now are saved first and deleted with the others, see ClientAssertions.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM participants.oauth_clients WHERE client_id = {id.Value.ToString()} FOR UPDATE", cancellationToken);
        if (await clients.FindByClientIdAsync(id.Value.ToString(), cancellationToken) is { } client)
        {
            // Also deletes the tokens of the client.
            await clients.DeleteAsync(client, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
