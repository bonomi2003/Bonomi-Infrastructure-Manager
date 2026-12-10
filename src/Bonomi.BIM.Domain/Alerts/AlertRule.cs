namespace Bonomi.BIM.Domain.Alerts;

/// <summary>Regra de alerta persistida e editável (RF126, RF127; SDD §17.2).</summary>
public sealed class AlertRule
{
    private AlertRule() { }

    public string Key { get; private set; } = "";
    public string Name { get; private set; } = "";
    public double Warning { get; private set; }
    public double Critical { get; private set; }
    public int ConsecutiveSamples { get; private set; }
    /// <summary>Escala invertida: quanto menor, pior (ex.: dias para o certificado vencer).</summary>
    public bool LowerIsWorse { get; private set; }
    public bool Enabled { get; private set; } = true;

    public static AlertRule Create(string key, string name, double warning, double critical, int samples, bool lowerIsWorse)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new DomainException("Chave da regra é obrigatória.");
        var r = new AlertRule { Key = key, Name = name, LowerIsWorse = lowerIsWorse };
        r.Update(warning, critical, samples, true);
        return r;
    }

    public void Update(double warning, double critical, int samples, bool enabled)
    {
        if (LowerIsWorse ? critical > warning : critical < warning)
            throw new DomainException(LowerIsWorse ? "Nesta regra o limite crítico deve ser menor ou igual ao de alerta."
                : "Limite crítico deve ser maior ou igual ao de alerta.");
        if (samples is < 1 or > 60) throw new DomainException("Janela deve ter de 1 a 60 amostras.");
        Warning = warning; Critical = critical; ConsecutiveSamples = samples; Enabled = enabled;
    }

    /// <summary>Nível pela janela de amostras consecutivas (evita alerta por oscilação, seção 10).</summary>
    public AlertLevel Evaluate(IReadOnlyList<double> samples)
    {
        if (!Enabled || samples.Count < ConsecutiveSamples) return AlertLevel.Normal;
        var window = samples.Skip(samples.Count - ConsecutiveSamples).ToList();
        bool Reaches(double v, double limit) => LowerIsWorse ? v <= limit : v >= limit;
        if (window.All(v => Reaches(v, Critical))) return AlertLevel.Critical;
        if (window.All(v => Reaches(v, Warning))) return AlertLevel.Warning;
        return AlertLevel.Normal;
    }

    public static class Keys
    {
        public const string Cpu = "cpu.sustained";
        public const string Memory = "memory.used";
        public const string Disk = "disk.used";
        public const string AgentSilence = "agent.silence";
        public const string SyncLag = "sync.lag";
        public const string HealthFailures = "health.failures";
        public const string SslExpiry = "ssl.expiry";
        public const string SqlExpress = "sqlexpress.usage";
        public const string BackupFailure = "backup.failure";
        public const string RestoreTestFailed = "restore.test.failed";
        public const string ContainerRestartLoop = "container.restart-loop";
        public const string SqlAutoClose = "sqlserver.auto-close";
        public const string SqlBlocking = "sqlserver.blocking";
        public const string AcronisBackupAge = "acronis.backup.age";
        public const string AcronisStatus = "acronis.status";
        public const string AcronisSync = "acronis.sync";
    }

    /// <summary>Valores iniciais da seção 10 da especificação.</summary>
    public static IEnumerable<AlertRule> Defaults() =>
    [
        Create(Keys.Cpu, "CPU sustentada (%)", 75, 90, 4, false),
        Create(Keys.Memory, "Memória utilizada (%)", 80, 95, 4, false),
        Create(Keys.Disk, "Disco utilizado (%)", 75, 90, 1, false),
        Create(Keys.AgentSilence, "Agente sem comunicação (s)", 30, 60, 1, false),
        Create(Keys.SyncLag, "Atraso de sincronização SQL (s)", 60, 120, 2, false),
        Create(Keys.HealthFailures, "Falhas seguidas de health check", 2, 3, 1, false),
        Create(Keys.SslExpiry, "Dias para o certificado SSL vencer", 30, 7, 1, true),
        Create(Keys.SqlExpress, "Banco Express perto do limite (%)", 70, 90, 1, false),
        Create(Keys.BackupFailure, "Backups com falha seguidos", 1, 3, 1, false),
        Create(Keys.RestoreTestFailed, "Testes de restauração com falha seguidos", 1, 1, 1, false),
        Create(Keys.ContainerRestartLoop, "Reinícios de container em 10 min", 3, 5, 1, false),
        Create(Keys.SqlAutoClose, "Banco com AUTO_CLOSE ligado", 1, 2, 1, false),
        Create(Keys.SqlBlocking, "Bloqueio no SQL Server (s)", 30, 120, 1, false),
        Create(Keys.AcronisBackupAge, "Acronis: horas desde o último backup com sucesso", 26, 50, 1, false),
        Create(Keys.AcronisStatus, "Acronis: estado da proteção (1 aviso, 2 erro)", 1, 2, 1, false),
        Create(Keys.AcronisSync, "Acronis: minutos sem sincronizar", 60, 180, 1, false),
    ];
}

/// <summary>Alerta = regra aplicada a um recurso, ex.: (cpu.sustained, server/{id}).</summary>
public sealed record AlertKey(string RuleKey, string Resource);
