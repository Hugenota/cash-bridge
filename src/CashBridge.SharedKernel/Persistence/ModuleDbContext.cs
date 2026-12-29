using Microsoft.EntityFrameworkCore;

namespace CashBridge.SharedKernel.Persistence;

/// <summary>
/// Base for the database context of a module. Each module has its own schema, with its own outbox and inbox.
/// </summary>
public abstract class ModuleDbContext(DbContextOptions options, string schema) : DbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.AddSharedKernelTypes();

    /// <summary>An overriding module must call the base method.</summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(schema);

        modelBuilder.Entity<OutboxMessage>(message =>
        {
            message.ToTable("outbox_messages");
            message.Property(m => m.Id).ValueGeneratedNever();
            message.Property(m => m.Payload).HasColumnType("jsonb");
            message.Property(m => m.Status).HasConversion<string>();
            message.HasIndex(m => m.NextAttemptAt).HasFilter("status = 'Pending'");
        });

        modelBuilder.Entity<InboxMessage>(message =>
        {
            message.ToTable("inbox_messages");
            message.HasKey(m => new { m.EventId, m.Handler });
        });
    }
}
