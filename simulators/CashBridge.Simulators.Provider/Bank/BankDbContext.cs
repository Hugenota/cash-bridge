using CashBridge.Simulators.Provider.Customers;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Simulators.Provider.Bank;

internal sealed class BankDbContext(DbContextOptions<BankDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Hold> Holds => Set<Hold>();

    public DbSet<Operation> Operations => Set<Operation>();

    public DbSet<Payment> Payments => Set<Payment>();

    /// <summary>
    /// Loads the account and blocks other changes to it until the transaction ends. Load its holds and payments
    /// only afterwards, otherwise they may already be out of date.
    /// </summary>
    public Task<Account?> LockAccountAsync(Guid id, CancellationToken cancellationToken) =>
        Accounts.FromSql($"""SELECT * FROM "Accounts" WHERE "Id" = {id} FOR UPDATE""").SingleOrDefaultAsync(cancellationToken);

    public async Task<long> SumActiveHoldsAsync(Guid account, DateTimeOffset now, CancellationToken cancellationToken) =>
        await Holds
            .Where(hold => hold.AccountId == account && hold.Status == HoldStatus.Active && hold.ExpiresAt > now)
            .SumAsync(hold => hold.Amount, cancellationToken);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // The code creates every identifier. Without ValueGeneratedNever EF Core takes a new row with a known key for a saved one.
        modelBuilder.Entity<Account>(account =>
        {
            account.Property(a => a.Id).ValueGeneratedNever();
            account.Property(a => a.Name).HasMaxLength(100);
            account.Property(a => a.Currency).HasMaxLength(3);
            account.Property(a => a.CustomerRef).HasMaxLength(64);
            account.ToTable(table => table.HasCheckConstraint("CK_Accounts_Balance", "\"Balance\" >= 0"));
        });
        modelBuilder.Entity<Hold>(hold =>
        {
            hold.Property(h => h.Id).ValueGeneratedNever();
            hold.HasOne<Account>().WithMany().HasForeignKey(h => h.AccountId);
            hold.Property(h => h.Currency).HasMaxLength(3);
            hold.Property(h => h.Status).HasConversion<string>().HasMaxLength(20);
            hold.ToTable(table => table.HasCheckConstraint("CK_Holds_Amount", "\"Amount\" > 0"));
        });
        modelBuilder.Entity<Operation>(operation =>
        {
            operation.Property(o => o.Id).ValueGeneratedNever();
            operation.Property(o => o.RejectionCode).HasMaxLength(64);
            operation.ComplexProperty(o => o.Order, order =>
            {
                order.Property(o => o.Type).HasMaxLength(20);
                order.Property(o => o.Target).HasMaxLength(100);
                order.Property(o => o.Currency).HasMaxLength(3);
            });
        });
        modelBuilder.Entity<Payment>(payment =>
        {
            payment.Property(p => p.Id).ValueGeneratedNever();
            payment.HasOne<Account>().WithMany().HasForeignKey(p => p.AccountId);
            payment.HasOne(p => p.Hold).WithMany().HasForeignKey(p => p.HoldId);
            payment.HasIndex(p => p.TransactionId).IsUnique();
            payment.Property(p => p.Currency).HasMaxLength(3);
            payment.Property(p => p.OperatorName).HasMaxLength(Payment.MaxOperatorName);
            payment.Property(p => p.DeviceAddress).HasMaxLength(Payment.MaxDeviceAddress);
            payment.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
            payment.Property(p => p.DeclineReason).HasConversion<string>().HasMaxLength(20);
        });
    }
}
