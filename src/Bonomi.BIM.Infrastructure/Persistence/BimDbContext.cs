using System.Text.Json;
using Bonomi.BIM.Domain.Acronis;
using Bonomi.BIM.Domain.Agents;
using Bonomi.BIM.Domain.Alerts;
using Bonomi.BIM.Domain.Applications;
using Microsoft.EntityFrameworkCore.ChangeTracking;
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
    public DbSet<Bonomi.BIM.Domain.Environments.Project> Projects => Set<Bonomi.BIM.Domain.Environments.Project>();
    public DbSet<Bonomi.BIM.Domain.Environments.ProjectEnvironment> Environments => Set<Bonomi.BIM.Domain.Environments.ProjectEnvironment>();
    public DbSet<ServerMetricSample> ServerMetrics => Set<ServerMetricSample>();
    public DbSet<ServerMetricHourly> ServerMetricsHourly => Set<ServerMetricHourly>();
    public DbSet<AuditEntry> AuditLogs => Set<AuditEntry>();
    public DbSet<DockerContainer> DockerContainers => Set<DockerContainer>();
    public DbSet<AgentCommand> AgentCommands => Set<AgentCommand>();
    public DbSet<SqlDatabase> SqlDatabases => Set<SqlDatabase>();
    public DbSet<BackupRecord> BackupFiles => Set<BackupRecord>();
    public DbSet<BackupPolicySettings> BackupPolicies => Set<BackupPolicySettings>();
    public DbSet<ReplicationGroup> ReplicationGroups => Set<ReplicationGroup>();
    public DbSet<ReplicaState> ReplicaStates => Set<ReplicaState>();
    public DbSet<ReplicationOperation> ReplicationOperations => Set<ReplicationOperation>();
    public DbSet<FailoverExecution> FailoverOperations => Set<FailoverExecution>();
    public DbSet<FailoverRehearsalRecord> FailoverRehearsals => Set<FailoverRehearsalRecord>();
    public DbSet<AuditCheckpoint> AuditCheckpoints => Set<AuditCheckpoint>();
    public DbSet<QuorumVoteRecord> QuorumVotes => Set<QuorumVoteRecord>();
    public DbSet<SqlRouteState> SqlRouteStates => Set<SqlRouteState>();
    public DbSet<MonitoredApplication> Applications => Set<MonitoredApplication>();
    public DbSet<HealthCheckRow> HealthChecks => Set<HealthCheckRow>();
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();
    public DbSet<AlertState> AlertStates => Set<AlertState>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<AcronisIntegration> AcronisIntegrations => Set<AcronisIntegration>();
    public DbSet<AcronisWorkload> AcronisWorkloads => Set<AcronisWorkload>();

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
        b.Entity<BimUser>().Property(x => x.DisplayName).HasMaxLength(100);

        b.Entity<Server>(e =>
        {
            e.Property(x => x.RemovalReason).HasMaxLength(500);
            e.Ignore(x => x.IsRemoved);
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
            e.HasIndex(x => x.CollectedAt);
        });

        // Projetos e ambientes (SDD §19.1). O ambiente padrão mantém o id que o painel já usava.
        var seededAt = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        b.Entity<Bonomi.BIM.Domain.Environments.Project>(e =>
        {
            e.ToTable("projects");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.Company).HasMaxLength(120);
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => x.Name).IsUnique();
            e.HasData(new
            {
                Id = Bonomi.BIM.Domain.Environments.DefaultEnvironment.ProjectId, Name = Bonomi.BIM.Domain.Environments.DefaultEnvironment.ProjectName,
                Company = "Bonomi Sistemas", Description = (string?)null, CreatedAt = seededAt
            });
        });
        b.Entity<Bonomi.BIM.Domain.Environments.ProjectEnvironment>(e =>
        {
            e.ToTable("environments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => new { x.ProjectId, x.Name }).IsUnique();
            e.HasOne<Bonomi.BIM.Domain.Environments.Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
            e.HasData(new
            {
                Id = Bonomi.BIM.Domain.Environments.DefaultEnvironment.EnvironmentId, ProjectId = Bonomi.BIM.Domain.Environments.DefaultEnvironment.ProjectId,
                Name = Bonomi.BIM.Domain.Environments.DefaultEnvironment.EnvironmentName, Kind = Bonomi.BIM.Domain.Environments.EnvironmentKind.Production,
                Description = (string?)null, CreatedAt = seededAt
            });
        });

        b.Entity<ServerMetricHourly>(e =>
        {
            e.ToTable("server_metrics_hourly");
            e.HasKey(x => new { x.ServerId, x.Hour });
            e.HasIndex(x => x.Hour);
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
            e.Ignore(x => x.RestartsInWindow);
            e.Ignore(x => x.IsRestartLooping);
            e.Property(x => x.RestartPolicy).HasMaxLength(50);
            e.Property(x => x.ComposeProject).HasMaxLength(DockerContainer.MaxNameLength);
            e.Property(x => x.ComposeService).HasMaxLength(DockerContainer.MaxNameLength);
            e.Property(x => x.Ports).HasMaxLength(DockerContainer.MaxDetailLength);
            e.Property(x => x.Networks).HasMaxLength(DockerContainer.MaxDetailLength);
            e.Property(x => x.Mounts).HasMaxLength(DockerContainer.MaxDetailLength);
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
            e.Property(x => x.Result).HasMaxLength(60000);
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
            e.Ignore(x => x.OptionWarnings);
            e.Ignore(x => x.NeedsOptionFix);
            e.Property(x => x.PageVerify).HasMaxLength(40);
            e.HasIndex(x => new { x.ServerId, x.InstanceName, x.Name }).IsUnique();
        });

        b.Entity<BackupPolicySettings>(e =>
        {
            e.ToTable("backup_policies");
            e.HasKey(x => x.Id);
            e.Property(x => x.InstanceName).HasMaxLength(128).IsRequired();
            e.Property(x => x.DatabaseName).HasMaxLength(SqlDatabase.MaxNameLength).IsRequired();
            e.Property(x => x.RestoreTestDay).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.UpdatedBy).HasMaxLength(200);
            e.Ignore(x => x.Values);
            e.HasIndex(x => new { x.ServerId, x.InstanceName, x.DatabaseName }).IsUnique();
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
            e.HasIndex(x => new { x.DatabaseId, x.FinishedAt }); // restauração a ponto no tempo (SDD §20)
            e.HasIndex(x => new { x.DatabaseId, x.BackupSetUuid });
        });

        b.Entity<ReplicationGroup>(e =>
        {
            e.ToTable("replication_groups");
            e.HasKey(x => x.Id);
            e.Property(x => x.RemovalReason).HasMaxLength(500);
            e.Ignore(x => x.IsRemoved);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(30);
            e.Property(x => x.FailoverMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Databases);
            e.Property(x => x.WitnessServerIds);
            e.Ignore(x => x.Lag);
            e.Ignore(x => x.VoterIds);
            e.Ignore(x => x.WriteEndpoint);
            e.Ignore(x => x.AutomaticPolicy);
            e.Property(x => x.AutomaticEnabledBy).HasMaxLength(200);
            e.Property(x => x.SingleOperatorEnabledBy).HasMaxLength(200);
            e.Ignore(x => x.IsSingleOperator);
            e.Property(x => x.SqlRoutingServerIds);
            e.Ignore(x => x.HasSqlRouting);
            e.Property(x => x.AutomaticLastState).HasMaxLength(30);
            e.OwnsMany(x => x.Members, m =>
            {
                m.ToTable("replication_members");
                m.WithOwner().HasForeignKey("GroupId");
                m.HasKey(x => x.Id);
                m.Property(x => x.Id).ValueGeneratedNever();
                m.Property(x => x.Role).HasConversion<string>().HasMaxLength(20);
                m.Property(x => x.ShippingPath).HasMaxLength(ReplicationGroup.MaxPathLength);
                m.Property(x => x.SqlEndpoint).HasMaxLength(255);
                m.Property(x => x.AgentEndpoint).HasMaxLength(255);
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

        b.Entity<MonitoredApplication>(e =>
        {
            e.ToTable("applications");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Description).HasMaxLength(1000);
            e.Property(x => x.Dependencies);
            e.OwnsMany(x => x.Endpoints, ep =>
            {
                ep.ToTable("application_endpoints");
                ep.WithOwner().HasForeignKey("ApplicationId");
                ep.HasKey(x => x.Id);
                ep.Property(x => x.Id).ValueGeneratedNever();
                ep.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
                ep.Property(x => x.Url).HasMaxLength(2000);
                ep.Property(x => x.AuthHeader).HasMaxLength(2000);
                ep.Ignore(x => x.Settings);
            });
            e.Navigation(x => x.Endpoints).HasField("_endpoints").UsePropertyAccessMode(PropertyAccessMode.Field);
            e.OwnsMany(x => x.Maintenance, m =>
            {
                m.ToTable("maintenance_windows");
                m.WithOwner().HasForeignKey("ApplicationId");
                m.HasKey(x => x.Id);
                m.Property(x => x.Id).ValueGeneratedNever();
                m.Property(x => x.Reason).HasMaxLength(500);
                m.Property(x => x.CreatedBy).HasMaxLength(200);
            });
            e.Navigation(x => x.Maintenance).HasField("_maintenance").UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        b.Entity<HealthCheckRow>(e =>
        {
            e.ToTable("health_check_results");
            e.HasKey(x => x.Id);
            e.Property(x => x.Error).HasMaxLength(1000);
            e.HasIndex(x => new { x.EndpointId, x.At });
            e.HasIndex(x => x.At);
        });

        b.Entity<AlertRule>(e =>
        {
            e.ToTable("alert_rules");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(60);
            e.Property(x => x.Name).HasMaxLength(200);
        });

        b.Entity<AlertState>(e =>
        {
            e.ToTable("alert_states");
            e.HasKey(x => x.Id);
            e.Property(x => x.RuleKey).HasMaxLength(60);
            e.Property(x => x.Resource).HasMaxLength(300);
            e.Property(x => x.RootResource).HasMaxLength(200);
            e.Property(x => x.RootName).HasMaxLength(200);
            e.Property(x => x.Message).HasMaxLength(1000);
            e.Property(x => x.Level).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Samples);
            e.Ignore(x => x.Key);
            e.HasIndex(x => new { x.RuleKey, x.Resource }).IsUnique();
        });

        b.Entity<Incident>(e =>
        {
            e.ToTable("incidents");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Number).IsUnique();
            e.Property(x => x.RootResource).HasMaxLength(200);
            e.Property(x => x.RootName).HasMaxLength(200);
            e.Property(x => x.Title).HasMaxLength(1200);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Severity).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Assignee).HasMaxLength(200);
            e.Property(x => x.RootCause).HasMaxLength(4000);
            e.Ignore(x => x.IsOpen);
            e.Ignore(x => x.TimeToAcknowledge);
            e.Ignore(x => x.TimeToResolve);
            e.HasIndex(x => new { x.RootResource, x.Status });
            e.HasIndex(x => x.OpenedAt);
            e.OwnsMany(x => x.Alerts, a =>
            {
                a.ToTable("incident_alerts");
                a.WithOwner().HasForeignKey("IncidentId");
                a.Property<int>("Id").ValueGeneratedOnAdd();
                a.HasKey("Id");
                a.Property(x => x.RuleKey).HasMaxLength(60);
                a.Property(x => x.Resource).HasMaxLength(300);
                a.Property(x => x.Message).HasMaxLength(1000);
                a.Property(x => x.Level).HasConversion<string>().HasMaxLength(20);
                a.Property(x => x.PeakLevel).HasConversion<string>().HasMaxLength(20);
                a.Ignore(x => x.Active);
            });
            e.Navigation(x => x.Alerts).HasField("_alerts").UsePropertyAccessMode(PropertyAccessMode.Field);
            e.OwnsMany(x => x.Timeline, t =>
            {
                t.ToTable("incident_events");
                t.WithOwner().HasForeignKey("IncidentId");
                t.Property<int>("Id").ValueGeneratedOnAdd();
                t.HasKey("Id");
                t.Property(x => x.Kind).HasMaxLength(30);
                t.Property(x => x.Actor).HasMaxLength(200);
                t.Property(x => x.Text).HasMaxLength(4000);
            });
            e.Navigation(x => x.Timeline).HasField("_timeline").UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        b.Entity<NotificationChannel>(e =>
        {
            e.ToTable("notification_channels");
            e.HasKey(x => x.Kind);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Settings).HasConversion(
                v => JsonSerializer.Serialize(v, json),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, json) ?? new Dictionary<string, string>(),
                new ValueComparer<Dictionary<string, string>>(
                    (a, c) => JsonSerializer.Serialize(a, json) == JsonSerializer.Serialize(c, json),
                    v => JsonSerializer.Serialize(v, json).GetHashCode(),
                    v => new Dictionary<string, string>(v)));
            e.Property(x => x.ProtectedSecret).HasMaxLength(4000);
            e.Property(x => x.LastError).HasMaxLength(1000);
        });

        // Acronis Cyber Protect Cloud (SDD §28).
        b.Entity<AcronisIntegration>(e =>
        {
            e.ToTable("acronis_integration");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(AcronisIntegration.MaxNameLength);
            e.Property(x => x.DatacenterUrl).HasMaxLength(300);
            e.Property(x => x.ClientId).HasMaxLength(200);
            e.Property(x => x.TenantId).HasMaxLength(64);
            e.Property(x => x.ProtectedSecret).HasMaxLength(4000);
            e.Property(x => x.LastError).HasMaxLength(500);
        });

        b.Entity<AcronisWorkload>(e =>
        {
            e.ToTable("acronis_workloads");
            e.HasKey(x => x.Id);
            e.Property(x => x.ExternalId).HasMaxLength(200);
            e.HasIndex(x => new { x.IntegrationId, x.ExternalId }).IsUnique();
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Status).HasMaxLength(50);
            e.Property(x => x.Plans).HasMaxLength(500);
            e.HasIndex(x => x.ServerId);
        });

        b.Entity<NotificationDelivery>(e =>
        {
            e.ToTable("notification_deliveries");
            e.HasKey(x => x.Id);
            e.Property(x => x.Channel).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Event).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Subject).HasMaxLength(1500);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => x.CreatedAt);
        });

        b.Entity<QuorumVoteRecord>(e =>
        {
            e.ToTable("quorum_votes");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.GroupId, x.VoterId }).IsUnique();
        });

        b.Entity<SqlRouteState>(e =>
        {
            e.ToTable("sql_route_states");
            e.HasKey(x => x.Id);
            e.Property(x => x.Endpoint).HasMaxLength(255);
            e.Property(x => x.Error).HasMaxLength(500);
            e.Property(x => x.Unreachable);
            e.HasIndex(x => new { x.GroupId, x.ServerId }).IsUnique();
        });

        b.Entity<FailoverRehearsalRecord>(e =>
        {
            e.ToTable("failover_rehearsals");
            e.HasKey(x => x.Id);
            e.Property(x => x.RequestedBy).HasMaxLength(200);
            e.HasIndex(x => new { x.ReplicationGroupId, x.At });
        });

        b.Entity<AuditCheckpoint>(e =>
        {
            e.ToTable("audit_checkpoints");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Sequence);
            e.Property(x => x.EntryHash).HasMaxLength(64);
            e.Property(x => x.KeyId).HasMaxLength(64);
            e.Property(x => x.Signature).HasMaxLength(200);
            e.Ignore(x => x.Payload);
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

/// <summary>Linha de health_check_results (o domínio usa <see cref="HealthCheckResult"/>).</summary>
public sealed class HealthCheckRow
{
    public Guid Id { get; set; }
    public Guid ApplicationId { get; set; }
    public Guid EndpointId { get; set; }
    public DateTimeOffset At { get; set; }
    public bool Up { get; set; }
    public int? StatusCode { get; set; }
    public int DurationMs { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset? CertificateExpiresAt { get; set; }

    public HealthCheckResult ToResult() => new(At, Up, StatusCode, DurationMs, Error, CertificateExpiresAt);
}
