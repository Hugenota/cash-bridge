using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Devices;

internal sealed class DevicesDbContext(DbContextOptions<DevicesDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "devices";

    public DbSet<Device> Devices => Set<Device>();

    public DbSet<DeviceKey> Keys => Set<DeviceKey>();

    public DbSet<DispenseCommand> Commands => Set<DispenseCommand>();

    public DbSet<DispenseResult> Results => Set<DispenseResult>();

    public DbSet<DeviceJournal> Journals => Set<DeviceJournal>();

    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();

    /// <summary>Whether an administrator has let the device in again. A key that the device replaced by itself does not count.</summary>
    public Task<bool> IsRegisteredSinceAsync(DeviceId device, DateTimeOffset since, CancellationToken cancellationToken) =>
        Set<DeviceAction>().AnyAsync(a => a.DeviceId == device && a.Action == DeviceAction.Registered && a.At >= since, cancellationToken);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Device>(device =>
        {
            device.ToTable("devices");
            device.Property(d => d.Id).ValueGeneratedNever();
            device.Property(d => d.Type).HasConversion<string>();
            device.Property(d => d.Address).HasMaxLength(Device.MaxAddressLength);
            device.ComplexProperty(d => d.Capabilities);
            device.PrimitiveCollection(d => d.Currencies).ElementType(currency => currency.HasConversion<CurrencyConverter>());
            device.Property(d => d.State).HasConversion<string>();
            device.HasIndex(d => d.CodeHash).IsUnique();
        });

        modelBuilder.Entity<DeviceKey>(key =>
        {
            key.ToTable("device_keys");
            key.Property(k => k.Id).HasMaxLength(64);
            key.HasOne<Device>().WithMany().HasForeignKey(k => k.DeviceId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DispenseCommand>(command =>
        {
            command.ToTable("dispense_commands");
            command.Property(c => c.Id).ValueGeneratedNever();
            command.Property(c => c.TransactionId);
            command.Property(c => c.ClaimDeadline);
            command.Property(c => c.CreatedAt);
            command.Property(c => c.Status).HasConversion<string>();
            command.Property(c => c.ClaimKey).HasMaxLength(DispenseCommand.MaxClaimKeyLength);
            command.HasOne<Device>().WithMany().HasForeignKey(c => c.DeviceId).OnDelete(DeleteBehavior.Restrict);
            command.HasIndex(c => new { c.DeviceId, c.ClaimDeadline }).HasFilter("status = 'Pending'");
        });

        modelBuilder.Entity<DispenseResult>(result =>
        {
            result.ToTable("dispense_results");
            result.HasOne<DispenseCommand>().WithMany().HasForeignKey(r => r.CommandId).OnDelete(DeleteBehavior.Restrict);
            result.HasOne<DeviceKey>().WithMany().HasForeignKey(r => r.KeyId).OnDelete(DeleteBehavior.Restrict);
            // The rule of the aggregate once more: a command never has two binding results.
            result.HasIndex(r => r.CommandId, "Binding").HasDatabaseName("ix_dispense_results_binding").IsUnique().HasFilter("is_binding");
            result.HasIndex(r => r.CommandId);
        });

        modelBuilder.Entity<DeviceJournal>(journal =>
        {
            journal.ToTable("device_journals");
            journal.Property(j => j.Id).ValueGeneratedNever();
            journal.Property(j => j.StartedAt);
            journal.Property(j => j.LastHash).HasMaxLength(64);
            journal.Property(j => j.BreakReason).HasMaxLength(40);
            journal.HasOne<Device>().WithMany().HasForeignKey(j => j.DeviceId).OnDelete(DeleteBehavior.Restrict);
            journal.HasOne<DeviceKey>().WithMany().HasForeignKey(j => j.KeyId).OnDelete(DeleteBehavior.Restrict);
            journal.HasIndex(j => j.DeviceId, "Current").HasDatabaseName("ix_device_journals_current").IsUnique().HasFilter("is_current");
            journal.HasIndex(j => j.DeviceId);
        });

        modelBuilder.Entity<JournalEntry>(entry =>
        {
            entry.ToTable("journal_entries");
            entry.HasKey(e => new { e.JournalId, e.Sequence });
            entry.Property(e => e.Type).HasMaxLength(JournalEntryHeader.MaxTypeLength);
            entry.HasOne<DeviceJournal>().WithMany().HasForeignKey(e => e.JournalId).OnDelete(DeleteBehavior.Restrict);
            entry.HasOne<DeviceKey>().WithMany().HasForeignKey(e => e.KeyId).OnDelete(DeleteBehavior.Restrict);
            entry.HasIndex(e => e.CommandId);
        });

        modelBuilder.Entity<DeviceAction>(action =>
        {
            action.ToTable("device_actions");
            action.Property(a => a.At);
            action.Property(a => a.Actor);
            action.Property(a => a.Action);
            action.HasOne<Device>().WithMany().HasForeignKey(a => a.DeviceId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
