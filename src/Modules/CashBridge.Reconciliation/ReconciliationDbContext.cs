using CashBridge.SharedKernel;
using CashBridge.SharedKernel.Idempotency;
using CashBridge.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CashBridge.Reconciliation;

internal sealed class ReconciliationDbContext(DbContextOptions<ReconciliationDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "reconciliation";

    public DbSet<ReconciliationCase> Cases => Set<ReconciliationCase>();

    /// <summary>
    /// Loads the whole case and keeps its row locked until the end of the database transaction, so a second request sees
    /// what the first one has done.
    /// </summary>
    public async Task<ReconciliationCase?> FindForUpdateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Without a transaction the lock would end immediately.");
        }

        // Two statements: the second one starts after the lock is held, so it reads the latest saved state.
        await Database.ExecuteSqlAsync($"SELECT 1 FROM reconciliation.cases WHERE id = {id} FOR UPDATE", cancellationToken);

        return await Cases.AsSingleQuery().Include(c => c.Evidence).Include(c => c.Proposals)
            .SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
    }

    public async Task<ReconciliationCase?> FindOpenForUpdateAsync(TransactionId transaction, CancellationToken cancellationToken)
    {
        var id = await Cases.Where(c => c.TransactionId == transaction && c.Status != CaseStatus.Closed)
            .Select(c => (Guid?)c.Id)
            .SingleOrDefaultAsync(cancellationToken);

        return id is null ? null : await FindForUpdateAsync(id.Value, cancellationToken) is { Status: not CaseStatus.Closed } found ? found : null;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.AddIdempotencyKeys();

        modelBuilder.Entity<ReconciliationCase>(item =>
        {
            item.ToTable("cases");
            item.Property(c => c.Id).ValueGeneratedNever();
            item.Property(c => c.Status).HasConversion<string>();
            item.Property(c => c.Reason).HasConversion<string>();
            item.Ignore(c => c.Current);

            // Further evidence belongs to the open case.
            item.HasIndex(c => c.TransactionId).IsUnique().HasFilter("status <> 'Closed'");
            item.HasIndex(c => new { c.Status, c.OpenedAt });
            item.HasIndex(c => c.DeviceId).HasFilter("status <> 'Closed'");
            item.HasMany(c => c.Evidence).WithOne().HasForeignKey(e => e.CaseId).OnDelete(DeleteBehavior.Restrict);
            item.HasMany(c => c.Proposals).WithOne().HasForeignKey(p => p.CaseId).OnDelete(DeleteBehavior.Restrict);

            // Every change is made under a row lock. This stops a change that somebody makes without it.
            item.Property<uint>("xmin").IsRowVersion();
        });

        modelBuilder.Entity<CaseEvidence>(evidence =>
        {
            evidence.ToTable("case_evidence");
            evidence.HasKey(e => new { e.CaseId, e.Number });
        });

        modelBuilder.Entity<Proposal>(proposal =>
        {
            proposal.ToTable("proposals", table =>
                table.HasCheckConstraint("ck_proposals_four_eyes", "status <> 'Approved' OR (ended_by_id IS NOT NULL AND ended_by_id <> author_id)"));
            proposal.Property(p => p.Id).ValueGeneratedNever();
            proposal.Property(p => p.Kind).HasConversion<string>();
            proposal.Property(p => p.Status).HasConversion<string>();
            proposal.HasIndex(p => p.CaseId);
        });
    }
}
