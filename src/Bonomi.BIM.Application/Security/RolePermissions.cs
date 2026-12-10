using Bonomi.BIM.Domain;

namespace Bonomi.BIM.Application.Security;

public static class Permissions
{
    public const string ServersRead = "servers.read";
    public const string ServersWrite = "servers.write";
    public const string AgentsRevoke = "agents.revoke";
    public const string UsersManage = "users.manage";
    public const string AuditRead = "audit.read";
    public const string DockerOperate = "docker.operate";
    public const string BackupsRun = "backups.run";
    public const string SyncManage = "sync.manage";
    public const string FailoverRequest = "failover.request";
    public const string FailoverApprove = "failover.approve";
    public const string AppsManage = "apps.manage";
    public const string AlertsManage = "alerts.manage";
    public const string IncidentsManage = "incidents.manage";
    public const string EnvironmentsManage = "environments.manage";
    /// <summary>Restauração a ponto no tempo: a cópia expõe todos os dados do banco (SDD §20.4).</summary>
    public const string RestoresRun = "restores.run";
    /// <summary>Texto de consultas pode ter dados (SDD §25, D30).</summary>
    public const string DatabasesDiagnose = "databases.diagnose";
    /// <summary>Criar banco e corrigir opções (SDD §25, D27/D31).</summary>
    public const string DatabasesManage = "databases.manage";
    /// <summary>Logs de containers podem ter dados sensíveis (SDD §24, D21).</summary>
    public const string DockerLogs = "docker.logs";

    public static readonly IReadOnlyList<string> All =
        [ServersRead, ServersWrite, AgentsRevoke, UsersManage, AuditRead, DockerOperate, BackupsRun, SyncManage, FailoverRequest, FailoverApprove,
         AppsManage, AlertsManage, IncidentsManage, EnvironmentsManage, RestoresRun, DockerLogs, DatabasesDiagnose, DatabasesManage];
}

/// <summary>Mapa perfil → permissões (seção 17, SDD §12.2).</summary>
public static class RolePermissions
{
    private static readonly Dictionary<AccessRole, string[]> Map = new()
    {
        [AccessRole.SuperAdmin] = [.. Permissions.All],
        [AccessRole.InfrastructureAdmin] = [Permissions.ServersRead, Permissions.ServersWrite, Permissions.AgentsRevoke, Permissions.DockerOperate, Permissions.BackupsRun, Permissions.SyncManage, Permissions.FailoverRequest,
            Permissions.AppsManage, Permissions.AlertsManage, Permissions.IncidentsManage, Permissions.EnvironmentsManage, Permissions.RestoresRun, Permissions.DockerLogs,
            Permissions.DatabasesDiagnose, Permissions.DatabasesManage],
        [AccessRole.DatabaseAdmin] = [Permissions.ServersRead, Permissions.BackupsRun, Permissions.SyncManage, Permissions.FailoverRequest, Permissions.IncidentsManage, Permissions.RestoresRun,
            Permissions.DatabasesDiagnose, Permissions.DatabasesManage],
        [AccessRole.DevOps] = [Permissions.ServersRead, Permissions.DockerOperate, Permissions.DockerLogs, Permissions.AppsManage, Permissions.IncidentsManage],
        [AccessRole.Operator] = [Permissions.ServersRead, Permissions.IncidentsManage, Permissions.DockerLogs, Permissions.DatabasesDiagnose],
        [AccessRole.Approver] = [Permissions.ServersRead, Permissions.FailoverApprove],
        [AccessRole.Auditor] = [Permissions.ServersRead, Permissions.AuditRead],
        [AccessRole.Viewer] = [Permissions.ServersRead],
    };

    public static IReadOnlySet<string> For(IEnumerable<string> roles)
        => roles.Select(r => Enum.TryParse<AccessRole>(r, ignoreCase: false, out var role) ? role : (AccessRole?)null)
            .Where(r => r is not null)
            .SelectMany(r => Map[r!.Value])
            .ToHashSet(StringComparer.Ordinal);

    public static bool IsKnownRole(string role) => Enum.TryParse<AccessRole>(role, ignoreCase: false, out _);
}

/// <summary>MFA obrigatória para perfis administrativos (RNF004, SDD §12.3).</summary>
public static class MfaRule
{
    private static readonly HashSet<string> AdminRoles =
        [nameof(AccessRole.SuperAdmin), nameof(AccessRole.InfrastructureAdmin), nameof(AccessRole.DatabaseAdmin), nameof(AccessRole.Approver)];

    public static bool IsRequired(IEnumerable<string> roles) => roles.Any(AdminRoles.Contains);

    public static bool IsSatisfied(IEnumerable<string> roles, IEnumerable<string> amrValues, bool enforce)
        => !enforce || !IsRequired(roles) || amrValues.Contains("mfa", StringComparer.Ordinal);
}
