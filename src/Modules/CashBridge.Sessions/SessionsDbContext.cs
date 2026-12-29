using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Sessions;

internal sealed class SessionsDbContext(DbContextOptions<SessionsDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "sessions";

    public DbSet<QrSession> Sessions => Set<QrSession>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<QrSession>(session =>
        {
            session.ToTable("qr_sessions");
            session.Property(s => s.Id).ValueGeneratedNever();
            session.Property(s => s.OperationType).HasConversion<string>();
            session.Property(s => s.Status).HasConversion<string>();
            session.ComplexProperty(s => s.Claim);
            session.HasIndex(s => s.TokenHash).IsUnique();
            session.HasIndex(s => s.DeviceId).IsUnique().HasFilter("status = 'Open'");
            session.HasIndex(s => new { s.DeviceId, s.CreatedAt }).HasFilter("status = 'Claimed'");
        });

        modelBuilder.Entity<FailedClaims>(claims =>
        {
            claims.ToTable("failed_claims");
            claims.HasKey(c => c.ProviderId);
        });
    }
}
