using Bonomi.BIM.Application.Security;
using Bonomi.BIM.Domain;

namespace Bonomi.BIM.UnitTests.Security;

[Trait("Req", "RNF005")]
public class RolePermissionsTests
{
    [Fact]
    public void Every_role_can_read_servers()
    {
        foreach (var role in Enum.GetValues<AccessRole>())
            Assert.Contains(Permissions.ServersRead, RolePermissions.For([role.ToString()]));
    }

    [Theory]
    [InlineData(AccessRole.SuperAdmin, true)]
    [InlineData(AccessRole.InfrastructureAdmin, true)]
    [InlineData(AccessRole.Operator, false)]
    [InlineData(AccessRole.Viewer, false)]
    public void Only_infrastructure_admins_write_servers(AccessRole role, bool allowed)
        => Assert.Equal(allowed, RolePermissions.For([role.ToString()]).Contains(Permissions.ServersWrite));

    [Theory, Trait("Req", "RF039")]
    [InlineData(AccessRole.SuperAdmin, true)]
    [InlineData(AccessRole.InfrastructureAdmin, true)]
    [InlineData(AccessRole.DevOps, true)]
    [InlineData(AccessRole.Operator, false)]
    [InlineData(AccessRole.DatabaseAdmin, false)]
    [InlineData(AccessRole.Auditor, false)]
    [InlineData(AccessRole.Viewer, false)]
    public void Docker_operations_are_for_infrastructure_and_devops(AccessRole role, bool allowed)
        => Assert.Equal(allowed, RolePermissions.For([role.ToString()]).Contains(Permissions.DockerOperate));

    [Theory, Trait("Req", "RF068")]
    [InlineData(AccessRole.SuperAdmin, true)]
    [InlineData(AccessRole.InfrastructureAdmin, true)]
    [InlineData(AccessRole.DatabaseAdmin, true)]
    [InlineData(AccessRole.DevOps, false)]
    [InlineData(AccessRole.Operator, false)]
    [InlineData(AccessRole.Viewer, false)]
    public void Manual_backups_are_for_database_and_infrastructure_admins(AccessRole role, bool allowed)
        => Assert.Equal(allowed, RolePermissions.For([role.ToString()]).Contains(Permissions.BackupsRun));

    [Theory, Trait("Req", "RF079")]
    [InlineData(AccessRole.SuperAdmin, true)]
    [InlineData(AccessRole.InfrastructureAdmin, true)]
    [InlineData(AccessRole.DatabaseAdmin, true)]
    [InlineData(AccessRole.DevOps, false)]
    [InlineData(AccessRole.Approver, false)]
    [InlineData(AccessRole.Viewer, false)]
    public void Sync_groups_are_managed_by_database_and_infrastructure_admins(AccessRole role, bool allowed)
        => Assert.Equal(allowed, RolePermissions.For([role.ToString()]).Contains(Permissions.SyncManage));

    [Theory, Trait("Req", "RF103")]
    [InlineData(AccessRole.SuperAdmin, true, true)]
    [InlineData(AccessRole.InfrastructureAdmin, true, false)]
    [InlineData(AccessRole.DatabaseAdmin, true, false)]
    [InlineData(AccessRole.Approver, false, true)]
    [InlineData(AccessRole.DevOps, false, false)]
    [InlineData(AccessRole.Operator, false, false)]
    public void Failover_is_requested_by_admins_and_approved_by_approvers(AccessRole role, bool request, bool approve)
    {
        var p = RolePermissions.For([role.ToString()]);
        Assert.Equal(request, p.Contains(Permissions.FailoverRequest));
        Assert.Equal(approve, p.Contains(Permissions.FailoverApprove));
    }

    [Fact]
    public void Only_super_admin_manages_users()
    {
        Assert.Contains(Permissions.UsersManage, RolePermissions.For(["SuperAdmin"]));
        Assert.DoesNotContain(Permissions.UsersManage, RolePermissions.For(["InfrastructureAdmin", "Approver"]));
    }

    [Fact]
    public void Auditor_reads_audit_but_cannot_change_anything()
    {
        var p = RolePermissions.For(["Auditor"]);
        Assert.Contains(Permissions.AuditRead, p);
        Assert.DoesNotContain(Permissions.ServersWrite, p);
        Assert.DoesNotContain(Permissions.AgentsRevoke, p);
    }

    [Fact]
    public void Permissions_of_multiple_roles_are_combined_and_unknown_roles_ignored()
    {
        var p = RolePermissions.For(["Auditor", "InfrastructureAdmin", "Hacker"]);
        Assert.Contains(Permissions.AuditRead, p);
        Assert.Contains(Permissions.ServersWrite, p);
    }

    [Theory, Trait("Req", "RF126"), Trait("Req", "RF135")]
    [InlineData("SuperAdmin", true, true, true)]
    [InlineData("InfrastructureAdmin", true, true, true)]
    [InlineData("DatabaseAdmin", false, false, true)]
    [InlineData("DevOps", true, false, true)]
    [InlineData("Operator", false, false, true)]
    [InlineData("Viewer", false, false, false)]
    [InlineData("Auditor", false, false, false)]
    public void Monitoring_permissions_follow_sdd_17_6(string role, bool apps, bool alerts, bool incidents)
    {
        var p = RolePermissions.For([role]);
        Assert.Equal(apps, p.Contains(Permissions.AppsManage));
        Assert.Equal(alerts, p.Contains(Permissions.AlertsManage));
        Assert.Equal(incidents, p.Contains(Permissions.IncidentsManage));
    }

    [Fact]
    public void No_roles_means_no_permissions()
        => Assert.Empty(RolePermissions.For([]));
}

[Trait("Req", "RNF004")]
public class MfaRuleTests
{
    [Theory]
    [InlineData("SuperAdmin", true)]
    [InlineData("InfrastructureAdmin", true)]
    [InlineData("DatabaseAdmin", true)]
    [InlineData("Approver", true)]
    [InlineData("Operator", false)]
    [InlineData("Viewer", false)]
    [InlineData("Auditor", false)]
    public void Administrative_roles_require_mfa(string role, bool required)
        => Assert.Equal(required, MfaRule.IsRequired([role]));

    [Fact]
    public void Satisfied_only_with_mfa_amr_claim_when_required()
    {
        Assert.False(MfaRule.IsSatisfied(["SuperAdmin"], amrValues: ["pwd"], enforce: true));
        Assert.True(MfaRule.IsSatisfied(["SuperAdmin"], amrValues: ["mfa"], enforce: true));
        Assert.True(MfaRule.IsSatisfied(["Viewer"], amrValues: [], enforce: true));
        Assert.True(MfaRule.IsSatisfied(["SuperAdmin"], amrValues: [], enforce: false));
    }
}
