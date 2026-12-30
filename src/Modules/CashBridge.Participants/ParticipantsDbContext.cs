using CashBridge.Participants.Identity;
using CashBridge.SharedKernel.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using OpenIddict.EntityFrameworkCore.Models;

namespace CashBridge.Participants;

/// <summary>Participants, their OAuth clients and tokens, and the employees who use the BackOffice.</summary>
internal sealed class ParticipantsDbContext(DbContextOptions<ParticipantsDbContext> options) : ModuleDbContext(options, Schema)
{
    public const string Schema = "participants";

    public DbSet<Participant> Participants => Set<Participant>();

    public DbSet<AdminAction> AdminActions => Set<AdminAction>();

    public DbSet<UsedClientAssertion> UsedClientAssertions => Set<UsedClientAssertion>();

    public DbSet<SignInAttempts> SignInAttempts => Set<SignInAttempts>();

    public DbSet<IdentityUser<Guid>> Users => Set<IdentityUser<Guid>>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Participant>(participant =>
        {
            participant.ToTable("participants");
            participant.Property(p => p.Id).ValueGeneratedNever();
            participant.Property(p => p.Name).HasMaxLength(100);
            participant.Property(p => p.Type).HasConversion<string>();
            participant.Property(p => p.ClientId).HasMaxLength(100);
            participant.HasIndex(p => p.ClientId).IsUnique();
        });

        modelBuilder.Entity<AdminAction>(action =>
        {
            action.ToTable("admin_actions");
            action.Property(a => a.At);
            action.Property(a => a.Actor);
            action.Property(a => a.Action);
            action.Property(a => a.Target);
        });

        modelBuilder.Entity<UsedClientAssertion>(assertion =>
        {
            assertion.ToTable("used_client_assertions");
            assertion.HasKey(a => new { a.ClientId, a.Jti });
            assertion.Property(a => a.ClientId).HasMaxLength(100);
            assertion.Property(a => a.Jti).HasMaxLength(UsedClientAssertion.MaxJtiLength);
            assertion.HasIndex(a => a.ExpiresAt);
        });

        modelBuilder.Entity<SignInAttempts>(attempts =>
        {
            attempts.ToTable("sign_in_attempts");
            attempts.HasKey(a => new { a.NameHash, a.Address });
            attempts.Property(a => a.Address).HasMaxLength(50);
            attempts.HasIndex(a => a.FailuresEndAt);
        });

        // Only the parts of ASP.NET Core Identity that the platform uses: no external logins, contact data or second factor.
        modelBuilder.Entity<IdentityUser<Guid>>(user =>
        {
            user.ToTable("users");
            user.Property(u => u.Id).ValueGeneratedNever();
            user.Property(u => u.UserName).HasMaxLength(256);
            user.Property(u => u.NormalizedUserName).HasMaxLength(256);
            user.HasIndex(u => u.NormalizedUserName).IsUnique();
            user.Property(u => u.ConcurrencyStamp).IsConcurrencyToken();
            user.Ignore(u => u.Email).Ignore(u => u.NormalizedEmail).Ignore(u => u.EmailConfirmed);
            user.Ignore(u => u.PhoneNumber).Ignore(u => u.PhoneNumberConfirmed).Ignore(u => u.TwoFactorEnabled);
        });
        modelBuilder.Entity<IdentityRole<Guid>>(role =>
        {
            role.ToTable("roles");
            role.Property(r => r.Id).ValueGeneratedNever();
            role.HasIndex(r => r.NormalizedName).IsUnique();
            role.Property(r => r.ConcurrencyStamp).IsConcurrencyToken();
        });
        modelBuilder.Entity<IdentityUserRole<Guid>>(userRole =>
        {
            userRole.ToTable("user_roles");
            userRole.HasKey(r => new { r.UserId, r.RoleId });
            userRole.HasOne<IdentityUser<Guid>>().WithMany().HasForeignKey(r => r.UserId);
            userRole.HasOne<IdentityRole<Guid>>().WithMany().HasForeignKey(r => r.RoleId);
        });

        modelBuilder.UseOpenIddict<Guid>();
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreApplication<Guid>>().ToTable("oauth_clients");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().ToTable("oauth_authorizations");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreScope<Guid>>().ToTable("oauth_scopes");
        modelBuilder.Entity<OpenIddictEntityFrameworkCoreToken<Guid>>().ToTable("oauth_tokens");
    }
}
