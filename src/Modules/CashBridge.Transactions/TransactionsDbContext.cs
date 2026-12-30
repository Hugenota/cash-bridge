using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Transactions;

internal sealed class TransactionsDbContext(DbContextOptions<TransactionsDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "transactions";
    public const string HoldIndex = "ix_withdrawals_hold";

    public DbSet<WithdrawalTransaction> Withdrawals => Set<WithdrawalTransaction>();

    /// <summary>
    /// Loads a withdrawal and keeps its row locked until the end of the database transaction. A second request waits
    /// and then sees the new status, so it gets a proper refusal instead of a conflict while saving.
    /// </summary>
    public async Task<WithdrawalTransaction?> FindForUpdateAsync(TransactionId id, CancellationToken cancellationToken)
    {
        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Without a transaction the lock would end immediately.");
        }

        // Two statements: the second one starts after the lock is held, so it reads the latest saved state.
        await Database.ExecuteSqlAsync($"SELECT 1 FROM transactions.withdrawals WHERE id = {id.Value} FOR UPDATE", cancellationToken);

        return await Withdrawals.SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddIdempotencyKeys();

        modelBuilder.Entity<WithdrawalTransaction>(withdrawal =>
        {
            withdrawal.ToTable("withdrawals");
            withdrawal.Property(w => w.Id).ValueGeneratedNever();
            withdrawal.Property(w => w.Status).HasConversion<string>();
            withdrawal.HasIndex(w => w.SessionId).IsUnique();
            withdrawal.HasIndex(w => w.DeviceId)
                .HasFilter("status IN ('AwaitingAuthorization', 'Authorized', 'Dispensing', 'DispenseUnknown')");
            withdrawal.HasIndex(w => w.NextProviderAttemptAt).HasFilter("next_provider_attempt_at IS NOT NULL");
            withdrawal.HasIndex(w => w.DeadlineAt).HasFilter("deadline_at IS NOT NULL");
            withdrawal.HasIndex(w => new { w.CreatedAt, w.Id });
            withdrawal.Property(w => w.ReconciliationReason).HasConversion<string>();

            // One hold pays for one withdrawal. Otherwise the mistake would come out after the cash is gone.
            withdrawal.HasIndex(w => new { w.ProviderId, w.HoldReference }).HasDatabaseName(HoldIndex).IsUnique()
                .HasFilter("hold_reference IS NOT NULL");
            withdrawal.HasMany(w => w.History).WithOne().HasForeignKey(e => e.WithdrawalId).OnDelete(DeleteBehavior.Restrict);

            // Every change is made under a row lock. This stops a change that somebody makes without it.
            withdrawal.Property<uint>("xmin").IsRowVersion();
        });

        modelBuilder.Entity<WithdrawalEvent>(entry =>
        {
            entry.ToTable("transaction_events");
            entry.HasKey(e => new { e.WithdrawalId, e.Sequence });
            entry.Property(e => e.From).HasColumnName("from_status").HasConversion<string>();
            entry.Property(e => e.To).HasColumnName("to_status").HasConversion<string>();
        });
    }
}
