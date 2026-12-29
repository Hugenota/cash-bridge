using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Transactions;

internal sealed class TransactionsDbContext(DbContextOptions<TransactionsDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "transactions";

    public DbSet<WithdrawalTransaction> Withdrawals => Set<WithdrawalTransaction>();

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
        });
    }
}
