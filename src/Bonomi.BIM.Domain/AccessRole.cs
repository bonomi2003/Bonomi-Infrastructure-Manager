namespace Bonomi.BIM.Domain;

/// <summary>Perfis de acesso (seção 17 da especificação).</summary>
public enum AccessRole
{
    SuperAdmin,
    InfrastructureAdmin,
    DatabaseAdmin,
    DevOps,
    Operator,
    Approver,
    Auditor,
    Viewer
}
