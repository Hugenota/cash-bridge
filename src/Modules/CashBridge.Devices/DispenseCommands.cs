using System.Security.Cryptography;
using CashBridge.Devices.Contracts;
using CashBridge.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CashBridge.Devices;

/// <summary>Commands seen from both sides: the module that orders them, and the device that carries them out.</summary>
internal sealed partial class DispenseCommands(
    DevicesDbContext context, CommandBell bell, TimeProvider clock, ILogger<DispenseCommands> logger) : IDispenseCommands
{
    public async Task OrderAsync(DispenseOrder order, CancellationToken cancellationToken)
    {
        if (await AddAsync(order, cancellationToken))
        {
            bell.Ring(order.DeviceId, order.CommandId);
        }
        else if (!(await context.Commands.AsNoTracking().SingleAsync(c => c.Id == order.CommandId, cancellationToken)).Matches(order))
        {
            throw DifferentOrder(order);
        }
    }

    public async Task<WithdrawalAnswer> WithdrawAsync(DispenseOrder order, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        // Leaves a trace of a command that has not been ordered yet, so a late order finds it withdrawn.
        await AddAsync(order, cancellationToken);
        var command = (await LockAsync(order.CommandId, cancellationToken))!;
        if (!command.Matches(order))
        {
            throw DifferentOrder(order);
        }

        var answer = command.Withdraw();
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return answer;
    }

    /// <summary>What the device may take over now, the most urgent first.</summary>
    public async Task<IReadOnlyList<DispenseCommand>> ListPendingAsync(DeviceId device, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();

        return await context.Commands.AsNoTracking()
            .Where(command => command.DeviceId == device && command.Status == CommandStatus.Pending && command.ClaimDeadline > now)
            .OrderBy(command => command.ClaimDeadline)
            .ToListAsync(cancellationToken);
    }

    public async Task<Result<DispenseCommand>> ClaimAsync(Guid id, DeviceId device, string key, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(id, cancellationToken) is not { } command || command.DeviceId != device)
        {
            return CommandErrors.NotFound;
        }

        if (command.Claim(key, clock.GetUtcNow()) is { } refusal)
        {
            return refusal;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return command;
    }

    /// <summary>
    /// The signature is verified on the received bytes, before anything in them is read. A true signature under a result
    /// that cannot be accepted is a proof, so it is stored as well.
    /// </summary>
    public async Task<Result> ReportAsync(
        Guid id, DeviceId device, byte[] entryBytes, byte[] signature, CancellationToken cancellationToken)
    {
        var key = await context.Keys.AsNoTracking()
            .SingleOrDefaultAsync(k => k.DeviceId == device && k.EndedAt == null, cancellationToken);
        if (key is null || !IsSigned(key, entryBytes, signature))
        {
            return CommandErrors.SignatureInvalid;
        }

        if (DispenseResultEntry.Read(entryBytes) is not { } entry || entry.CommandId != id || entry.DeviceId != device)
        {
            return CommandErrors.ResultInvalid;
        }

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(id, cancellationToken) is not { } command || command.DeviceId != device)
        {
            return CommandErrors.NotFound;
        }

        if (command.TransactionId != entry.TransactionId || command.Amount.Currency != entry.Dispensed.Currency)
        {
            return CommandErrors.ResultInvalid;
        }

        var first = command.Status == CommandStatus.Claimed;
        var refusal = command.Report(entry.Dispensed);
        if (first || (refusal is not null && !await IsKnownAsync(id, entry.Dispensed, cancellationToken)))
        {
            context.Add(new DispenseResult
            {
                CommandId = id,
                KeyId = key.Id,
                Entry = entryBytes,
                Signature = signature,
                Dispensed = entry.Dispensed,
                IsBinding = first,
                ReceivedAt = clock.GetUtcNow(),
            });
            if (refusal is not null)
            {
                command.Contradict(entry.Dispensed);
                LogContradiction(id, device.Value, entry.Dispensed.MinorUnits, command.Status, command.DispensedMinorUnits);
            }

            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return refusal is null ? Result.Success : refusal;
    }

    private static bool IsSigned(DeviceKey key, byte[] entry, byte[] signature)
    {
        using var publicKey = ECDsa.Create();
        publicKey.ImportSubjectPublicKeyInfo(key.PublicKey, out _);

        return publicKey.VerifyData(entry, signature, HashAlgorithmName.SHA256);
    }

    private static InvalidOperationException DifferentOrder(DispenseOrder order) =>
        new($"The command {order.CommandId} was already used for a different order.");

    /// <summary>Returns false when a command with this identifier exists.</summary>
    private async Task<bool> AddAsync(DispenseOrder order, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(order.Amount.MinorUnits);

        return await context.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO devices.dispense_commands
                (id, device_id, transaction_id, amount_minor_units, amount_currency, claim_deadline, created_at, status)
            VALUES ({order.CommandId}, {order.DeviceId.Value}, {order.TransactionId.Value}, {order.Amount.MinorUnits},
                {order.Amount.Currency.Code}, {order.ClaimDeadline.ToUniversalTime()}, {clock.GetUtcNow()}, {nameof(CommandStatus.Pending)})
            ON CONFLICT (id) DO NOTHING
            """,
            cancellationToken) == 1;
    }

    /// <summary>Waits for other changes of the command to end, and reads it only then.</summary>
    private async Task<DispenseCommand?> LockAsync(Guid id, CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlAsync($"SELECT 1 FROM devices.dispense_commands WHERE id = {id} FOR UPDATE", cancellationToken);

        return await context.Commands.SingleOrDefaultAsync(command => command.Id == id, cancellationToken);
    }

    private Task<bool> IsKnownAsync(Guid command, Money dispensed, CancellationToken cancellationToken) =>
        context.Results.AnyAsync(
            result => result.CommandId == command && result.Dispensed.MinorUnits == dispensed.MinorUnits, cancellationToken);

    [LoggerMessage(LogLevel.Warning,
        "A signed result contradicts command {CommandId} of device {DeviceId}: {Dispensed} minor units, but the command is {Status} with {Binding}")]
    private partial void LogContradiction(Guid commandId, Guid deviceId, long dispensed, CommandStatus status, long? binding);
}
