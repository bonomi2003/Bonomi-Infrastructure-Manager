using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Audit;
using Bonomi.BIM.Domain.Databases;
using Bonomi.BIM.Domain.Docker;
using Bonomi.BIM.Domain.Failover;
using Bonomi.BIM.Domain.Replication;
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
    public DbSet<DockerContainer> DockerContainers => Set<DockerContainer>();
    public DbSet<AgentCommand> AgentCommands => Set<AgentCommand>();
    public DbSet<SqlDatabase> SqlDatabases => Set<SqlDatabase>();
    public DbSet<BackupRecord> BackupFiles => Set<BackupRecord>();
    public DbSet<ReplicationGroup> ReplicationGroups => Set<ReplicationGroup>();
    public DbSet<ReplicaState> ReplicaStates => Set<ReplicaState>();
    public DbSet<ReplicationOperation> ReplicationOperations => Set<ReplicationOperation>();
    public DbSet<FailoverExecution> FailoverOperations => Set<FailoverExecution>();
    public DbSet<QuorumVoteRecord> QuorumVotes => Set<QuorumVoteRecord>();

    /// <summary>Chave do lock consultivo que serializa a cauda da cadeia de auditoria no PostgreSQL.</summary>
    public const long AuditChainLockKey = 0x42494D_0001;

    /// <summary>
    /// Auditoria encadeada sob concorrência (RNF012): no PostgreSQL, os registros novos são reencadeados sobre o último
    /// registro já gravado dentro de uma transação com lock consultivo. Sem isso, duas requisições simultâneas
    /// calculavam a mesma sequência e uma delas falhava com violação de unicidade.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var pending = ChangeTracker.Entries<AuditEntry>().Where(e => e.State == EntityState.Added)
            .Select(e => e.Entity).OrderBy(a => a.Sequence).ToList();
        if (pending.Count == 0 || !Database.IsNpgsql()) return await base.SaveChangesAsync(cancellationToken);

        var owns = Database.CurrentTransaction is null;
        await using var tx = owns ? await Database.BeginTransactionAsync(cancellationToken) : null;
        await Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({AuditChainLockKey})", cancellationToken);

        var previous = await AuditLogs.AsNoTracking().OrderByDescending(a => a.Sequence).FirstOrDefaultAsync(cancellationToken);
        foreach (var e in pending)
        {
            Entry(e).State = EntityState.Detached;
            var rechained = AuditEntry.Create(previous, e.Actor, e.Origin, e.Action, e.Target, e.Result, e.Details, e.At);
            AuditLogs.Add(rechained);
            previous = rechained;
        }

        var count = await base.SaveChangesAsync(cancellationToken);
        if (tx is not null) await tx.CommitAsync(cancellationToken);
        return count;
    }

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
                a.Property(p => p.CertificateThumbprint).HasColumnName("agent_certificate_thumbprint").HasMaxLength(64);
                a.Property(p => p.CertificateExpiresAt).HasColumnName("agent_certificate_expires_at");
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

        b.Entity<DockerContainer>(e =>
        {
            e.ToTable("docker_containers");
            e.HasKey(x => x.Id);
            e.Property(x => x.ContainerId).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(DockerContainer.MaxNameLength).IsRequired();
            e.Property(x => x.Image).HasMaxLength(DockerContainer.MaxImageLength).IsRequired();
            e.Property(x => x.StatusText).HasMaxLength(DockerContainer.MaxStatusLength);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Ignore(x => x.ShortId);
            e.HasIndex(x => new { x.ServerId, x.ContainerId }).IsUnique();
        });

        b.Entity<AgentCommand>(e =>
        {
            e.ToTable("agent_commands");
            e.HasKey(x => x.Id);
            e.Property(x => x.CommandType).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Payload).HasMaxLength(4000);
            e.Property(x => x.IdempotencyKey).HasMaxLength(100).IsRequired();
            e.Property(x => x.RequestedByName).HasMaxLength(200);
            e.Property(x => x.Target).HasMaxLength(300);
            e.Property(x => x.Result).HasMaxLength(1000);
            e.Property(x => x.ErrorMessage).HasMaxLength(1000);
            e.Ignore(x => x.IsFinished);
            e.HasIndex(x => new { x.AgentId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => new { x.AgentId, x.Status });
            e.HasIndex(x => x.CreatedAt);
        });

        b.Entity<SqlDatabase>(e =>
        {
            e.ToTable("sql_databases");
            e.HasKey(x => x.Id);
            e.Property(x => x.InstanceName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(SqlDatabase.MaxNameLength).IsRequired();
            e.Property(x => x.Version).HasMaxLength(50);
            e.Property(x => x.Edition).HasMaxLength(100);
            e.Property(x => x.State).HasMaxLength(30);
            e.Property(x => x.RecoveryModel).HasConversion<string>().HasMaxLength(20);
            e.Ignore(x => x.ExpressLimit);
            e.HasIndex(x => new { x.ServerId, x.InstanceName, x.Name }).IsUnique();
        });

        b.Entity<BackupRecord>(e =>
        {
            e.ToTable("backup_files");
            e.HasKey(x => x.Id);
            e.Property(x => x.BackupType).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.FileName).HasMaxLength(260);
            e.Property(x => x.FilePath).HasMaxLength(1000);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.ErrorMessage).HasMaxLength(1000);
            foreach (var lsn in new[] { nameof(BackupRecord.FirstLsn), nameof(BackupRecord.LastLsn), nameof(BackupRecord.CheckpointLsn), nameof(BackupRecord.DatabaseBackupLsn) })
                e.Property(lsn).HasPrecision(25, 0);
            e.Ignore(x => x.Duration);
            e.HasIndex(x => new { x.DatabaseId, x.RecordedAt });
            e.HasIndex(x => new { x.DatabaseId, x.BackupSetUuid });
        });

        b.Entity<ReplicationGroup>(e =>
        {
            e.ToTable("replication_groups");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.FailoverMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Databases);
            e.Property(x => x.WitnessServerIds);
            e.Ignore(x => x.Lag);
            e.Ignore(x => x.VoterIds);
            e.Ignore(x => x.WriteEndpoint);
            e.OwnsMany(x => x.Members, m =>
            {
                m.ToTable("replication_members");
                m.WithOwner().HasForeignKey("GroupId");
                m.HasKey(x => x.Id);
                m.Property(x => x.Id).ValueGeneratedNever();
                m.Property(x => x.Role).HasConversion<string>().HasMaxLength(20);
                m.Property(x => x.ShippingPath).HasMaxLength(ReplicationGroup.MaxPathLength);
                m.Property(x => x.SqlEndpoint).HasMaxLength(255);
                m.HasIndex(x => x.ServerId);
            });
            e.Navigation(x => x.Members).HasField("_members").UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        b.Entity<ReplicaState>(e =>
        {
            e.ToTable("replication_states");
            e.HasKey(x => x.Id);
            e.Property(x => x.DatabaseName).HasMaxLength(128).IsRequired();
            e.Property(x => x.SqlState).HasMaxLength(30);
            e.Property(x => x.RestoredLsn).HasPrecision(25, 0);
            e.Property(x => x.BlockReason).HasMaxLength(50);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => new { x.GroupId, x.MemberId, x.DatabaseName }).IsUnique();
        });

        b.Entity<ReplicationOperation>(e =>
        {
            e.ToTable("replication_operations");
            e.HasKey(x => x.Id);
            e.Property(x => x.DatabaseName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.FileName).HasMaxLength(260);
            e.Property(x => x.FirstLsn).HasPrecision(25, 0);
            e.Property(x => x.LastLsn).HasPrecision(25, 0);
            e.Property(x => x.Message).HasMaxLength(1000);
            e.Property(x => x.IdempotencyKey).HasMaxLength(450).IsRequired();
            e.HasIndex(x => new { x.MemberId, x.IdempotencyKey }).IsUnique();
            e.HasIndex(x => new { x.GroupId, x.OccurredAt });
        });

        b.Entity<FailoverExecution>(e =>
        {
            e.ToTable("failover_operations");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.FencingMethod).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.ApproverRole).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.RequestedByName).HasMaxLength(200);
            e.Property(x => x.ApprovedByName).HasMaxLength(200);
            e.Property(x => x.FencingEvidence).HasMaxLength(1000);
            e.Property(x => x.ShippingPath).HasMaxLength(ReplicationGroup.MaxPathLength);
            e.Ignore(x => x.NextStep);
            e.Ignore(x => x.IsPromotionDone);
            e.Ignore(x => x.IsActive);
            e.Ignore(x => x.ObservedRto);
            e.Ignore(x => x.ObservedRpoSeconds);
            e.Ignore(x => x.ApprovalExpiresAt);
            e.Ignore(x => x.Approval);
            e.OwnsMany(x => x.Steps, st =>
            {
                st.ToTable("failover_steps");
                st.WithOwner().HasForeignKey("OperationId");
                st.HasKey(x => x.Id);
                st.Property(x => x.Id).ValueGeneratedNever();
                st.Property(x => x.Type).HasConversion<string>().HasMaxLength(40);
                st.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
                st.Property(x => x.Detail).HasMaxLength(1000);
                st.Property(x => x.Error).HasMaxLength(1000);
            });
            e.Navigation(x => x.Steps).HasField("_steps").UsePropertyAccessMode(PropertyAccessMode.Field);
            e.HasIndex(x => new { x.ReplicationGroupId, x.RequestedAt });
            e.HasIndex(x => x.Status);
        });

        b.Entity<QuorumVoteRecord>(e =>
        {
            e.ToTable("quorum_votes");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.GroupId, x.VoterId }).IsUnique();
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
