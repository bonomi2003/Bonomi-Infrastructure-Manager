namespace Bonomi.BIM.Agent;

public sealed class AgentOptions
{
    public const string Section = "Agent";
    public string ServerUrl { get; set; } = "http://localhost:8080/";
    public Guid ServerId { get; set; }
    public string? EnrollmentToken { get; set; }
    public string StateDirectory { get; set; } = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Bonomi", "Agent")
        : "/var/lib/bonomi-agent";
    public int HeartbeatIntervalSeconds { get; set; } = 10;

    /// <summary>Endereço do AgentGateway gRPC (ex.: https://bim-01:8443). Se definido, o agente usa mTLS.</summary>
    public string? GrpcUrl { get; set; }

    public DockerAgentOptions Docker { get; set; } = new();
    public SqlServerAgentOptions SqlServer { get; set; } = new();
    public PeerAgentOptions Peer { get; set; } = new();
}

/// <summary>Agent:Peer (SDD §23): recebedor mTLS de backups enviados direto pelo agente do primário.</summary>
public sealed class PeerAgentOptions
{
    /// <summary>Porta do recebedor; 0 = desligado.</summary>
    public int Port { get; set; }
    /// <summary>Endereço de escuta (padrão: todas as interfaces).</summary>
    public string? Bind { get; set; }
}

/// <summary>Agent:SqlServer (SDD §14). Sem ConnectionString o módulo fica desligado.</summary>
public sealed class SqlServerAgentOptions
{
    public string? ConnectionString { get; set; }
    /// <summary>Diretório de backup como o SQL Server o vê (ex.: D:\Backups ou /var/opt/mssql/backup).</summary>
    public string? BackupDirectory { get; set; }
    /// <summary>O mesmo diretório como o agente o vê, se for diferente (SQL Server em container).</summary>
    public string? LocalBackupDirectory { get; set; }
    /// <summary>Destino da cópia verificada por SHA-256 (opcional).</summary>
    public string? TransferDirectory { get; set; }
    public bool AutomaticBackups { get; set; } = true;
    public string FullBackupAtUtc { get; set; } = "02:00";
    public int LogIntervalSeconds { get; set; } = 30;
    public int MonitorIntervalSeconds { get; set; } = 60;
    /// <summary>Pasta de entrada da réplica como o SQL Server a vê (SDD §15.2). Sem ela o agente não restaura.</summary>
    public string? InboxDirectory { get; set; }
    /// <summary>A mesma pasta como o agente a vê, se for diferente (SQL Server em container).</summary>
    public string? LocalInboxDirectory { get; set; }
    /// <summary>Raízes que a tela pode listar ao escolher a pasta de entrega (SDD §21.5). Vazio = não lista nada.</summary>
    public string[] ShippingRoots { get; set; } = [];
    public int SyncIntervalSeconds { get; set; } = 10;
    /// <summary>Bancos com backup automático (SDD §30, D55); vazio = nenhum, "*" = todos os bancos de usuário.</summary>
    public string[] Databases { get; set; } = [];
}

/// <summary>Agent:Docker (SDD §13.4).</summary>
public sealed class DockerAgentOptions
{
    /// <summary>Coleta de inventário (somente leitura).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Executa start/stop/restart. Desligado por padrão (seção 17: privilégios mínimos).</summary>
    public bool AllowOperations { get; set; }

    /// <summary>unix:///var/run/docker.sock ou npipe://./pipe/docker_engine (padrão conforme o sistema).</summary>
    public string? Endpoint { get; set; }

    public int InventoryIntervalSeconds { get; set; } = 15;
}
