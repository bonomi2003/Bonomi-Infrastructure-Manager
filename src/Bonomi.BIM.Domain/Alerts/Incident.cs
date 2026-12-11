using System.Globalization;
using System.Text;

namespace Bonomi.BIM.Domain.Alerts;

public enum IncidentStatus { Open, Acknowledged, Resolved }

public sealed class IncidentAlert
{
    private IncidentAlert() { }
    internal IncidentAlert(AlertKey key, AlertLevel level, string message, DateTimeOffset at)
    {
        RuleKey = key.RuleKey; Resource = key.Resource; Level = level; PeakLevel = level; Message = message; RaisedAt = at; UpdatedAt = at;
    }

    public string RuleKey { get; private set; } = "";
    public string Resource { get; private set; } = "";
    public AlertLevel Level { get; private set; }
    public AlertLevel PeakLevel { get; private set; }
    public string Message { get; private set; } = "";
    public DateTimeOffset RaisedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public bool Active => Level != AlertLevel.Normal;

    internal void Set(AlertLevel level, string message, DateTimeOffset at)
    {
        Level = level; Message = message; UpdatedAt = at;
        if (level > PeakLevel) PeakLevel = level;
    }
}

public sealed record IncidentEvent(DateTimeOffset At, string Kind, string Actor, string Text);

/// <summary>
/// Incidente agrupado por recurso raiz (RF132, D12): abre com o primeiro alerta (RF134), sobe de severidade com os
/// seguintes e encerra sozinho quando todos voltam ao normal, ou manualmente com causa raiz (RF137, RF138).
/// </summary>
public sealed class Incident
{
    private readonly List<IncidentAlert> _alerts = new();
    private readonly List<IncidentEvent> _timeline = new();

    private Incident() { }

    public Guid Id { get; private set; }
    public long Number { get; private set; }
    /// <summary>Recurso raiz do agrupamento: server/{id}, application/{id}, sync-group/{id}.</summary>
    public string RootResource { get; private set; } = "";
    public string RootName { get; private set; } = "";
    public string Title { get; private set; } = "";
    public IncidentStatus Status { get; private set; }
    public AlertLevel Severity { get; private set; }
    public string? Assignee { get; private set; }
    public string? RootCause { get; private set; }
    public bool AutoResolved { get; private set; }
    public DateTimeOffset OpenedAt { get; private set; }
    public DateTimeOffset? AcknowledgedAt { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }
    public IReadOnlyList<IncidentAlert> Alerts => _alerts;
    public IReadOnlyList<IncidentEvent> Timeline => _timeline;
    public bool IsOpen => Status != IncidentStatus.Resolved;
    public TimeSpan? TimeToAcknowledge => AcknowledgedAt - OpenedAt;

    /// <summary>Número sequencial legível (#12), dado pelo repositório ao gravar.</summary>
    public void AssignNumber(long number)
    {
        if (Number != 0) throw new DomainException("Incidente já numerado.");
        Number = number;
    }
    public TimeSpan? TimeToResolve => ResolvedAt - OpenedAt;

    public static Incident Open(string rootResource, string rootName, AlertKey key, AlertLevel level, string message, DateTimeOffset now)
    {
        if (level == AlertLevel.Normal) throw new DomainException("Incidente só abre com alerta ativo.");
        var i = new Incident
        {
            Id = Guid.CreateVersion7(now), RootResource = rootResource, RootName = rootName, Title = $"{rootName}: {message}",
            Status = IncidentStatus.Open, Severity = level, OpenedAt = now,
        };
        i._alerts.Add(new IncidentAlert(key, level, message, now));
        i._timeline.Add(new IncidentEvent(now, "opened", "bim", $"{Label(level)}: {message}"));
        return i;
    }

    /// <summary>Registra o nível atual de um alerta do recurso. Devolve true se a severidade do incidente subiu.</summary>
    public bool Observe(AlertKey key, AlertLevel level, string message, DateTimeOffset now)
        => ObserveChange(key, level, message, now) == IncidentChange.Escalated;

    /// <summary>Aplica a leitura e diz o que mudou para quem precisa ser avisado (RF132, RF133, SDD §33 D65).</summary>
    public IncidentChange ObserveChange(AlertKey key, AlertLevel level, string message, DateTimeOffset now)
    {
        if (!IsOpen) throw new DomainException("Incidente encerrado.");
        var alert = _alerts.FirstOrDefault(a => a.RuleKey == key.RuleKey && a.Resource == key.Resource);
        var before = alert?.Level ?? AlertLevel.Normal;
        if (alert is null)
        {
            if (level == AlertLevel.Normal) return IncidentChange.None;
            _alerts.Add(alert = new IncidentAlert(key, level, message, now));
            _timeline.Add(new IncidentEvent(now, "alert", "bim", $"{Label(level)}: {message}"));
        }
        else if (alert.Level != level)
        {
            alert.Set(level, message, now);
            _timeline.Add(new IncidentEvent(now, level == AlertLevel.Normal ? "recovered" : "alert", "bim",
                level == AlertLevel.Normal ? $"Normalizado: {message}" : $"{Label(level)}: {message}"));
        }

        if (_alerts.All(a => !a.Active))
        {
            Status = IncidentStatus.Resolved; ResolvedAt = now; AutoResolved = true;
            _timeline.Add(new IncidentEvent(now, "resolved", "bim", "Todos os alertas voltaram ao normal."));
            return IncidentChange.None;
        }
        var current = _alerts.Where(a => a.Active).Max(a => a.Level);
        if (current > Severity) { Severity = current; return IncidentChange.Escalated; }
        return level == AlertLevel.Critical && before != AlertLevel.Critical ? IncidentChange.NewCriticalAlert : IncidentChange.None;
    }

    public void Acknowledge(string by, DateTimeOffset now)
    {
        EnsureOpen();
        if (Status == IncidentStatus.Acknowledged) return;
        Status = IncidentStatus.Acknowledged; AcknowledgedAt = now;
        Assignee ??= by;
        _timeline.Add(new IncidentEvent(now, "acknowledged", by, "Assumiu o incidente."));
    }

    public void Assign(string assignee, string by, DateTimeOffset now)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(assignee)) throw new DomainException("Informe o responsável.");
        Assignee = assignee.Trim();
        _timeline.Add(new IncidentEvent(now, "assigned", by, $"Responsável: {Assignee}"));
    }

    public void AddNote(string text, string by, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new DomainException("A anotação não pode ficar vazia.");
        _timeline.Add(new IncidentEvent(now, "note", by, text.Trim()));
    }

    public void Resolve(string rootCause, string by, DateTimeOffset now)
    {
        EnsureOpen();
        if (string.IsNullOrWhiteSpace(rootCause)) throw new DomainException("Informe a causa raiz para encerrar.");
        RootCause = rootCause.Trim();
        foreach (var a in _alerts.Where(a => a.Active)) a.Set(AlertLevel.Normal, a.Message, now);
        Status = IncidentStatus.Resolved; ResolvedAt = now; AutoResolved = false;
        _timeline.Add(new IncidentEvent(now, "resolved", by, $"Encerrado. Causa raiz: {RootCause}"));
    }

    /// <summary>Causa raiz definida depois do encerramento automático.</summary>
    public void SetRootCause(string rootCause, string by, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(rootCause)) throw new DomainException("Informe a causa raiz.");
        RootCause = rootCause.Trim();
        _timeline.Add(new IncidentEvent(now, "note", by, $"Causa raiz: {RootCause}"));
    }

    private void EnsureOpen()
    {
        if (!IsOpen) throw new DomainException("Incidente encerrado.");
    }

    public static string Label(AlertLevel level) => level switch
    {
        AlertLevel.Critical => "Crítico", AlertLevel.Warning => "Alerta", _ => "Normal"
    };

    /// <summary>Relatório de causa raiz (RF138).</summary>
    public string ToMarkdownReport()
    {
        static string Dur(TimeSpan? t) => t is null ? "—" : t.Value.TotalMinutes < 1 ? $"{t.Value.TotalSeconds:0} s"
            : t.Value.TotalHours < 1 ? $"{t.Value.TotalMinutes:0} min" : $"{(int)t.Value.TotalHours} h {t.Value.Minutes} min";
        static string F(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine($"# {Title}").AppendLine();
        sb.AppendLine($"- Incidente: #{Number}");
        sb.AppendLine($"- Severidade máxima: {Label(Severity)}");
        sb.AppendLine($"- Aberto: {F(OpenedAt)}");
        sb.AppendLine($"- Encerrado: {(ResolvedAt is { } r ? F(r) : "em aberto")}{(AutoResolved ? " (automático)" : "")}");
        sb.AppendLine($"- Responsável: {Assignee ?? "—"}");
        sb.AppendLine($"- MTTA: {Dur(TimeToAcknowledge)} · MTTR: {Dur(TimeToResolve)}").AppendLine();
        sb.AppendLine("## Causa raiz").AppendLine().AppendLine(RootCause ?? "Não informada.").AppendLine();
        sb.AppendLine("## Alertas").AppendLine().AppendLine("| Regra | Recurso | Pico | Último | Início |").AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var a in _alerts) sb.AppendLine($"| {a.RuleKey} | {a.Resource} | {Label(a.PeakLevel)} | {a.Message} | {F(a.RaisedAt)} |");
        sb.AppendLine().AppendLine("## Linha do tempo").AppendLine();
        foreach (var e in _timeline) sb.AppendLine($"- {F(e.At)} · {e.Actor} · {e.Text}");
        return sb.ToString();
    }
}

/// <summary>Indicadores de recuperação (RF139).</summary>
public sealed record IncidentMetrics(int Total, int Open, TimeSpan? MeanTimeToAcknowledge, TimeSpan? MeanTimeToResolve)
{
    public static IncidentMetrics From(IEnumerable<Incident> incidents)
    {
        var list = incidents.ToList();
        static TimeSpan? Mean(IEnumerable<TimeSpan> s) { var l = s.ToList(); return l.Count == 0 ? null : TimeSpan.FromTicks((long)l.Average(t => t.Ticks)); }
        return new(list.Count, list.Count(i => i.IsOpen),
            Mean(list.Where(i => i.TimeToAcknowledge is not null).Select(i => i.TimeToAcknowledge!.Value)),
            Mean(list.Where(i => i.TimeToResolve is not null).Select(i => i.TimeToResolve!.Value)));
    }
}

/// <summary>O que uma leitura mudou num incidente aberto (SDD §33, D65).</summary>
public enum IncidentChange { None, Escalated, NewCriticalAlert }
