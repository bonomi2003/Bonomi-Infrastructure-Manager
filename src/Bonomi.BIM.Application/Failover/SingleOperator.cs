using Bonomi.BIM.Application.Abstractions;
using Bonomi.BIM.Contracts.Failover;

namespace Bonomi.BIM.Application.Failover;

public enum MfaConfirmation { Confirmed, Invalid, AlreadyUsed, LockedOut, NotEnrolled }

/// <summary>Confere na hora um código do autenticador do operador (SDD §39, D79). Cada código vale uma confirmação.</summary>
public interface IOperatorMfa
{
    Task<MfaConfirmation> ConfirmAsync(Guid userId, string code, CancellationToken ct);
}

/// <summary>Modo operador único (SDD §39): quem pediu aprova o próprio pedido com um código MFA.</summary>
public sealed partial class FailoverService
{
    public async Task ConfigureSingleOperatorAsync(Guid groupId, SingleOperatorRequest req, Actor actor, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var g = await GroupAsync(groupId, ct);
        if (req.Enabled == g.IsSingleOperator) return;
        var action = req.Enabled ? "failover.single-operator.enable" : "failover.single-operator.disable";
        if (req.Enabled)
        {
            await ConfirmOperatorAsync(actor, req.MfaCode, action, $"sync-group/{g.Id}", ct);
            g.EnableSingleOperator(actor.Name, now);
        }
        else g.DisableSingleOperator(now);
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, $"sync-group/{g.Id}", "Success",
            $"nome={g.Name}{(req.Enabled ? " mfa=sim" : "")}", now), ct);
        await servers.SaveChangesAsync(ct);
        await _notifier.SyncChangedAsync(g.Id, ct);
    }

    /// <summary>Falha fechada: sem confirmação, audita e recusa.</summary>
    private async Task ConfirmOperatorAsync(Actor actor, string? code, string action, string target, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ForbiddenException("Informe o código do seu autenticador para confirmar.");
        var result = mfa is null || actor.UserId is not { } user ? MfaConfirmation.NotEnrolled : await mfa.ConfirmAsync(user, code.Trim(), ct);
        if (result == MfaConfirmation.Confirmed) return;
        await audit.RecordAsync(new AuditRecord(actor.Name, actor.Origin, action, target, "Failed", $"mfa={result}", clock.UtcNow), ct);
        await servers.SaveChangesAsync(ct);
        throw new ForbiddenException(result switch
        {
            MfaConfirmation.AlreadyUsed => "Este código já foi usado. Espere o próximo código do autenticador.",
            MfaConfirmation.LockedOut => "Conta bloqueada por excesso de tentativas. Tente de novo em 15 minutos.",
            MfaConfirmation.NotEnrolled => "Cadastre o autenticador (MFA) na sua conta antes de usar o modo operador único.",
            _ => "Código do autenticador inválido."
        });
    }
}
