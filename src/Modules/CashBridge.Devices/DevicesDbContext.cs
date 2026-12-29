using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Devices;

internal sealed class DevicesDbContext(DbContextOptions<DevicesDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "devices";

    public DbSet<Device> Devices => Set<Device>();

    public DbSet<DeviceKey> Keys => Set<DeviceKey>();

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
