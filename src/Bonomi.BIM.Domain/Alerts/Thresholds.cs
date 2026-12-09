namespace Bonomi.BIM.Domain.Alerts;

public enum AlertLevel { Normal, Warning, Critical }

public enum AlertTransition { None, Raised, Escalated, Deescalated, Resolved }

/// <summary>Regra de limite com janela de amostras consecutivas para evitar alertas por oscilação (seção 10).</summary>
public sealed record ThresholdRule
{
    public ThresholdRule(string Key, double Warning, double Critical, int ConsecutiveSamples)
    {
        if (string.IsNullOrWhiteSpace(Key)) throw new DomainException("Chave da regra é obrigatória.");
        if (Critical < Warning) throw new DomainException("Limite crítico deve ser maior ou igual ao de alerta.");
        if (ConsecutiveSamples < 1) throw new DomainException("Janela deve ter ao menos uma amostra.");
        this.Key = Key; this.Warning = Warning; this.Critical = Critical; this.ConsecutiveSamples = ConsecutiveSamples;
    }

    public string Key { get; }
    public double Warning { get; }
    public double Critical { get; }
    public int ConsecutiveSamples { get; }

    public static ThresholdRule Cpu { get; } = new("cpu.sustained", 75, 90, 4);
    public static ThresholdRule Memory { get; } = new("memory.used", 80, 95, 4);
    public static ThresholdRule Disk { get; } = new("disk.used", 75, 90, 1);
}

public static class ThresholdEvaluator
{
    public static AlertLevel Evaluate(ThresholdRule rule, IReadOnlyList<double> samples)
    {
        if (samples.Count < rule.ConsecutiveSamples) return AlertLevel.Normal;
        var window = samples.Skip(samples.Count - rule.ConsecutiveSamples).ToList();
        if (window.All(v => v >= rule.Critical)) return AlertLevel.Critical;
        if (window.All(v => v >= rule.Warning)) return AlertLevel.Warning;
        return AlertLevel.Normal;
    }
}

/// <summary>Evita notificações duplicadas (RF133) e informa recuperação.</summary>
public sealed class AlertDeduplicator
{
    private readonly Dictionary<(string Rule, string Resource), AlertLevel> _current = new();

    public AlertTransition Observe(string ruleKey, string resource, AlertLevel level, DateTimeOffset now)
    {
        var key = (ruleKey, resource);
        var previous = _current.GetValueOrDefault(key, AlertLevel.Normal);
        _current[key] = level;

        return (previous, level) switch
        {
            _ when previous == level => AlertTransition.None,
            (AlertLevel.Normal, _) => AlertTransition.Raised,
            (_, AlertLevel.Normal) => AlertTransition.Resolved,
            _ when level > previous => AlertTransition.Escalated,
            _ => AlertTransition.Deescalated
        };
    }
}
