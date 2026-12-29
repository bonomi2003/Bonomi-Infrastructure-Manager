namespace Bonomi.BIM.Domain.Failover;

public enum RehearsalStatus { Ok, Warning, Blocked }

public sealed record RehearsalStep(FailoverStepType Type, RehearsalStatus Status, string Title, string Explanation);

/// <summary>
/// O que o BIM sabe do grupo na hora do ensaio. <paramref name="Reasons"/> são os motivos do validador (os mesmos do pedido real);
/// <paramref name="PastRtoSeconds"/> vem do mais recente para o mais antigo.
/// </summary>
public sealed record RehearsalFacts(
    bool Planned, IReadOnlyList<string> Reasons, bool PrimaryOnline, string? TargetShippingPath, string? WriteEndpoint, string? TargetSqlEndpoint,
    int? PotentialLossSeconds, IReadOnlyList<int> PastRtoSeconds, bool TargetDirectShipping = false);

public sealed record RehearsalPlan(
    bool Ready, IReadOnlyList<RehearsalStep> Steps, int EstimatedRtoSeconds, string RtoBasis, int? EstimatedLossSeconds, IReadOnlyList<string> Blockers);

/// <summary>Ensaio guiado de failover (RF113, SDD §26, D32–D34): monta as etapas da execução sem executar nada.</summary>
public static class FailoverRehearsal
{
    public const int DefaultRtoSeconds = 60;
    public const int LossWarningSeconds = 300;
    public const int RtoHistory = 5;

    private static readonly string[] Ignored = [nameof(FailoverBlockReason.ApprovalMissing), nameof(FailoverBlockReason.ApprovalExpired),
        nameof(FailoverBlockReason.ApprovalForAnotherGeneration), nameof(FailoverBlockReason.ApproverNotAuthorized)];
    private static readonly string[] FencingReasons = [nameof(FailoverBlockReason.FencingNotConfirmed), nameof(FailoverBlockReason.FencingMethodNotAccepted)];
    private const string Quorum = nameof(FailoverBlockReason.QuorumNotReached);
    public const string ShippingMissing = "TargetShippingPathMissing";
    /// <summary>Endereço SQL fixo (SDD §41, D90).</summary>
    public const string RoutingNotReady = "RoutingNotReady";
    public const string RoutingTargetWithoutEndpoint = "RoutingTargetWithoutEndpoint";

    public static RehearsalPlan Plan(RehearsalFacts f)
    {
        var reasons = f.Reasons.Where(r => !Ignored.Contains(r)).Distinct().ToList();
        // D33: no ensaio de failover com o primário no ar, quórum e isolamento faltam por definição.
        var expected = f.Planned ? [] : reasons.Where(r => FencingReasons.Contains(r) || (r == Quorum && f.PrimaryOnline)).ToList();
        if (!f.Planned) reasons.RemoveAll(r => FencingReasons.Contains(r));
        var blockers = reasons.Except(expected).ToList();

        var steps = new List<RehearsalStep>
        {
            blockers.Count > 0
                ? new(FailoverStepType.ValidateConditions, RehearsalStatus.Blocked, "Validar condições", "Hoje a operação seria recusada: " + string.Join("; ", blockers.Select(Describe)) + ".")
                : new(FailoverStepType.ValidateConditions, RehearsalStatus.Ok, "Validar condições",
                    f.Planned ? "Réplica íntegra, agentes no ar e grupo livre. No pedido real, outra pessoa aprova." : "Réplica íntegra, agente do alvo no ar e grupo livre. No pedido real, outra pessoa aprova."),
        };

        if (f.Planned && string.IsNullOrWhiteSpace(f.TargetShippingPath) && !f.TargetDirectShipping)
        {
            blockers.Add(ShippingMissing);
            steps.Add(new(FailoverStepType.FencePrimary, RehearsalStatus.Blocked, "Rebaixar o primário",
                "O alvo não tem pasta de entrega: o antigo primário não teria por onde receber os logs depois da troca. Configure em Sincronização."));
        }
        else if (f.Planned)
            steps.Add(new(FailoverStepType.FencePrimary, RehearsalStatus.Ok, "Rebaixar o primário",
                "O agente do primário faz o último backup de log, deixa o banco em RESTORING e passa a receber logs do novo primário"
                + (f.TargetDirectShipping ? " (o último log vai ao alvo por envio direto entre agentes)." : ".")));
        else
            steps.Add(new(FailoverStepType.FencePrimary, RehearsalStatus.Warning, "Isolar o primário",
                "Numa queda de verdade, o BIM exige quórum (testemunhas confirmando a queda) e que você declare o isolamento do primário"
                + " (desligado, rede cortada). Com o primário no ar, o ensaio só mostra o caminho."
                + (expected.Contains(Quorum) ? " Hoje o quórum não confirma a queda, o que é o esperado." : "")));

        steps.Add(f.PotentialLossSeconds is > LossWarningSeconds
            ? new(FailoverStepType.ApplyRemainingLogs, RehearsalStatus.Warning, "Aplicar logs restantes",
                $"A réplica está {FormatSeconds(f.PotentialLossSeconds.Value)} atrás do último backup do primário: essa seria a perda se o primário caísse agora.")
            : new(FailoverStepType.ApplyRemainingLogs, RehearsalStatus.Ok, "Aplicar logs restantes",
                f.Planned ? "O alvo aplica todos os logs até o último do primário: perda zero na troca planejada."
                    : $"O alvo aplica os logs que já recebeu. Perda estimada: {(f.PotentialLossSeconds is { } l ? FormatSeconds(l) : "desconhecida")}."));
        steps.Add(new(FailoverStepType.PromoteReplica, RehearsalStatus.Ok, "Promover a réplica",
            "O BIM sobe a geração do grupo (o antigo primário perde a autoridade) e o agente roda RESTORE WITH RECOVERY no alvo."));
        steps.Add(string.IsNullOrWhiteSpace(f.WriteEndpoint)
            ? new(FailoverStepType.UpdateRouting, RehearsalStatus.Warning, "Atualizar o roteamento",
                "O grupo não publica endpoint de escrita: as aplicações precisariam ser apontadas à mão para o novo primário.")
            : new(FailoverStepType.UpdateRouting, RehearsalStatus.Ok, "Atualizar o roteamento",
                $"O endpoint de escrita do grupo passa a apontar para o alvo (hoje: {f.WriteEndpoint})."));
        steps.Add(string.IsNullOrWhiteSpace(f.TargetSqlEndpoint)
            ? new(FailoverStepType.ValidateApplication, RehearsalStatus.Warning, "Validar a aplicação",
                "O alvo não tem endpoint SQL configurado em Failover > Configurações: as aplicações não saberiam o novo endereço.")
            : new(FailoverStepType.ValidateApplication, RehearsalStatus.Ok, "Validar a aplicação",
                $"O agente confere que os bancos ficaram ONLINE e graváveis em {f.TargetSqlEndpoint}, e o BIM acompanha os health checks."));
        var (rto, basis) = EstimateRto(f.PastRtoSeconds);
        steps.Add(new(FailoverStepType.RecordResult, RehearsalStatus.Ok, "Registrar o resultado",
            $"O BIM mede o RTO e o RPO observados e audita a operação. RTO estimado: {FormatSeconds(rto)} ({basis})."));

        return new RehearsalPlan(blockers.Count == 0, steps, rto, basis, f.PotentialLossSeconds, blockers);
    }

    public static (int Seconds, string Basis) EstimateRto(IReadOnlyList<int> past)
    {
        var recent = past.Take(RtoHistory).OrderBy(x => x).ToList();
        if (recent.Count == 0) return (DefaultRtoSeconds, "sem histórico, valor padrão");
        var median = recent.Count % 2 == 1 ? recent[recent.Count / 2] : (recent[recent.Count / 2 - 1] + recent[recent.Count / 2]) / 2;
        return (median, $"mediana de {recent.Count} {(recent.Count == 1 ? "operação" : "operações")} deste grupo");
    }

    public static string FormatSeconds(int s) => s < 120 ? $"{s} s" : s < 7200 ? $"{s / 60} min" : $"{s / 3600} h";

    public static string Describe(string reason) => reason switch
    {
        nameof(FailoverBlockReason.GroupBusy) => "já existe uma operação em andamento no grupo",
        nameof(FailoverBlockReason.TargetNotSecondary) => "o alvo não é secundário do grupo",
        nameof(FailoverBlockReason.ReplicaChainBroken) => "a réplica do alvo não está íntegra (bloqueada, desconectada ou sem restauração)",
        nameof(FailoverBlockReason.QuorumNotReached) => "sem quórum confirmando a queda do primário",
        "TargetAgentOffline" => "o agente do alvo está fora do ar",
        "PrimaryOffline" => "a troca planejada exige o primário no ar",
        RoutingNotReady => "um servidor de aplicação não está pronto no endereço SQL fixo ou não alcança o SQL do alvo (veja o cartão em Failover)",
        RoutingTargetWithoutEndpoint => "o alvo não tem endpoint SQL, e as aplicações usam o endereço SQL fixo",
        ShippingMissing => "o alvo não tem pasta de entrega",
        _ => reason,
    };
}
