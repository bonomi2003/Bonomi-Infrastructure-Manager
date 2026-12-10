using Bonomi.BIM.Domain.Replication;

namespace Bonomi.BIM.Domain.Failover;

public enum FailoverBlockReason
{
    GroupBusy,
    TargetNotSecondary,
    ReplicaChainBroken,
    QuorumNotReached,
    FencingNotConfirmed,
    FencingMethodNotAccepted,
    ApprovalMissing,
    ApprovalExpired,
    ApprovalForAnotherGeneration,
    ApproverNotAuthorized,
    AutomaticFailoverDisabled
}

public sealed record FailoverApproval(Guid ApproverId, AccessRole Role, DateTimeOffset ApprovedAt, DateTimeOffset ExpiresAt, long Generation);

public sealed record FailoverRequest(
    ReplicationGroup Group,
    Guid TargetMemberId,
    bool ReplicaChainIntact,
    QuorumDecision Quorum,
    FencingProof? Fencing,
    FailoverApproval? Approval,
    bool Automatic,
    DateTimeOffset Now,
    bool Planned = false);

public sealed record FailoverValidationResult(
    bool IsAllowed,
    IReadOnlyList<FailoverBlockReason> Reasons,
    Guid GroupId,
    Guid TargetMemberId,
    long Generation);

/// <summary>
/// Decide se a promoção é segura (seção 8.4). Na dúvida, bloqueia. Retorna todos os motivos de bloqueio.
/// </summary>
public static class FailoverValidator
{
    public static FailoverValidationResult Validate(FailoverRequest r)
    {
        var g = r.Group;
        var reasons = new List<FailoverBlockReason>();

        if (g.Status is SynchronizationState.FailoverInProgress or SynchronizationState.Rebuilding)
            reasons.Add(FailoverBlockReason.GroupBusy);

        if (!g.IsSecondary(r.TargetMemberId))
            reasons.Add(FailoverBlockReason.TargetNotSecondary);

        if (!r.ReplicaChainIntact)
            reasons.Add(FailoverBlockReason.ReplicaChainBroken);

        // Troca planejada (RF111): o primário está no ar e ele mesmo se isola com tail-log NORECOVERY numa etapa
        // posterior; quórum de indisponibilidade e fencing declarado não se aplicam.
        if (!r.Planned)
        {
            if (!r.Quorum.Reached || r.Quorum.SubjectMemberId != g.PrimaryMemberId)
                reasons.Add(FailoverBlockReason.QuorumNotReached);

            if (r.Fencing is not { Confirmed: true } f || f.MemberId != g.PrimaryMemberId || f.Generation != g.Generation)
                reasons.Add(FailoverBlockReason.FencingNotConfirmed);
            if (r.Fencing is not null && !FencingProof.IsAccepted(r.Fencing.Method)
                && !(r.Automatic && r.Fencing.Method == FencingMethod.LeaseSelfFence))
                reasons.Add(FailoverBlockReason.FencingMethodNotAccepted);
        }

        if (r.Automatic)
        {
            if (g.FailoverMode != FailoverMode.Automatic)
                reasons.Add(FailoverBlockReason.AutomaticFailoverDisabled);
        }
        else if (r.Approval is null)
        {
            reasons.Add(FailoverBlockReason.ApprovalMissing);
        }
        else
        {
            if (r.Approval.ExpiresAt < r.Now) reasons.Add(FailoverBlockReason.ApprovalExpired);
            if (r.Approval.Generation != g.Generation) reasons.Add(FailoverBlockReason.ApprovalForAnotherGeneration);
            if (r.Approval.Role is not (AccessRole.Approver or AccessRole.SuperAdmin)) reasons.Add(FailoverBlockReason.ApproverNotAuthorized);
        }

        return new FailoverValidationResult(reasons.Count == 0, reasons, g.Id, r.TargetMemberId, g.Generation);
    }
}
