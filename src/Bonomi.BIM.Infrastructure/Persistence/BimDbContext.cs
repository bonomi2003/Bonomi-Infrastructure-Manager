using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Domain.Servers;
using Bonomi.BIM.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Bonomi.BIM.Infrastructure.Persistence;

public sealed class BimDbContext(DbContextOptions<BimDbContext> options)
    : IdentityDbContext<BimUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Server> Servers => Set<Server>();
    public DbSet<ServerMetricSample> ServerMetrics => Set<ServerMetricSample>();
    public DbSet<AuditEntry> AuditLogs => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<Server>(e =>
        {
            e.ToTable("servers");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Hostname).HasMaxLength(253).IsRequired();
            e.Property(x => x.PrivateIp).HasMaxLength(45).IsRequired();
            e.Property(x => x.PublicIp).HasMaxLength(45);
            e.Property(x => x.Provider).HasMaxLength(100);
            e.Property(x => x.Datacenter).HasMaxLength(100);
            e.Property(x => x.Purpose).HasMaxLength(200);
            e.Property(x => x.OperatingSystem).HasMaxLength(200);
            e.Property(x => x.UpdatedAt).IsConcurrencyToken();
            e.HasIndex(x => new { x.EnvironmentId, x.Name }).IsUnique();
            e.OwnsOne(x => x.EnrollmentToken, t =>
            {
                t.Property(p => p.Hash).HasColumnName("enrollment_token_hash").HasMaxLength(64);
                t.Property(p => p.IssuedAt).HasColumnName("enrollment_token_issued_at");
                t.Property(p => p.ExpiresAt).HasColumnName("enrollment_token_expires_at");
                t.Property(p => p.UsedAt).HasColumnName("enrollment_token_used_at");
            });
            e.OwnsOne(x => x.Agent, a =>
            {
                a.Property(p => p.Id).HasColumnName("agent_id");
                a.Property(p => p.CredentialHash).HasColumnName("agent_credential_hash").HasMaxLength(64);
                a.Property(p => p.Version).HasColumnName("agent_version").HasMaxLength(50);
                a.Property(p => p.EnrolledAt).HasColumnName("agent_enrolled_at");
                a.Property(p => p.RevokedAt).HasColumnName("agent_revoked_at");
                a.Property(p => p.RevocationReason).HasColumnName("agent_revocation_reason").HasMaxLength(500);
                a.HasIndex(p => p.Id).IsUnique();
            });
            e.Navigation(x => x.EnrollmentToken).IsRequired(false);
            e.Navigation(x => x.Agent).IsRequired(false);
        });

        b.Entity<ServerMetricSample>(e =>
        {
            e.ToTable("server_metrics");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ServerId, x.CollectedAt });
        });

        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("audit_logs");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Sequence).IsUnique();
            e.Property(x => x.Actor).HasMaxLength(200);
            e.Property(x => x.Origin).HasMaxLength(100);
            e.Property(x => x.Action).HasMaxLength(100);
            e.Property(x => x.Target).HasMaxLength(200);
            e.Property(x => x.Result).HasMaxLength(50);
            e.Property(x => x.PreviousHash).HasMaxLength(64);
            e.Property(x => x.Hash).HasMaxLength(64);
        });
    }
}
