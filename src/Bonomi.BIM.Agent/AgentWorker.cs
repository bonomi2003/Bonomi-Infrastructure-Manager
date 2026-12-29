using Bonomi.BIM.Agent.SqlServer.Sync;
using Bonomi.BIM.Agent.Commands;
using Bonomi.BIM.Agent.Communication;
using Bonomi.BIM.Agent.Docker;
using Bonomi.BIM.Agent.Sql;
using Bonomi.BIM.Agent.SqlServer;
using Bonomi.BIM.Contracts.Agents;
using Microsoft.Extensions.Options;

namespace Bonomi.BIM.Agent;

/// <summary>
/// Registra o agente (se necessário), escolhe o transporte (gRPC mTLS quando configurado, REST caso contrário),
/// mantém o ciclo de heartbeat e renova o certificado antes de expirar (HeartbeatService, seção 14.1).
/// </summary>
public sealed class AgentWorker(
    IBimClient client, HeartbeatSender sender, AgentIdentityStore store, AgentCertificateStore certificates,
    IOptions<AgentOptions> options, ILogger<AgentWorker> logger) : BackgroundService
{
    public static readonly string Version = typeof(AgentWorker).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private volatile GrpcAgentGatewayClient? _gateway;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var o = options.Value;
        // Endereço SQL fixo (SDD §41, D87): abre as portas já conhecidas antes de qualquer conversa com o BIM.
        await using var router = new SqlRouter(o.StateDirectory, new TcpPrimaryProbe(), m => logger.LogWarning("{Message}", m));
        await router.StartAsync(ct);
        var routing = RunRoutingLoopAsync(router, ct);
        try { await RunAsync(o, ct); }
        finally { await routing; }
    }

    private async Task RunRoutingLoopAsync(SqlRouter router, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                try { await router.RunOnceAsync(_gateway, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Falha ao atualizar o endereço SQL fixo; a rota atual continua."); }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunAsync(AgentOptions o, CancellationToken ct)
    {
        var identity = await EnsureEnrolledAsync(ct);
        if (identity is null) return;

        GrpcAgentGatewayClient? grpc = null;
        IHeartbeatTransport transport;
        if (!string.IsNullOrWhiteSpace(o.GrpcUrl) && certificates.HasCertificate)
        {
            grpc = new GrpcAgentGatewayClient(o.GrpcUrl, certificates);
            transport = grpc;
            logger.LogInformation("Heartbeat via gRPC mTLS em {Url}.", o.GrpcUrl);
        }
        else
        {
            transport = new RestHeartbeatTransport(client, identity);
            logger.LogInformation("Heartbeat via REST (sem certificado mTLS).");
        }

        _gateway = grpc;
        AgentCycle? cycle = null;
        Task sqlLoop = Task.CompletedTask;
        PeerReceiverHost? peer = null;
        if (grpc is not null)
        {
            var engine = CreateDockerEngine(o.Docker);
            var handlers = new List<IAgentCommandHandler>();
            if (engine is not null)
            {
                handlers.AddRange(ContainerCommandHandler.All(engine, o.Docker.AllowOperations));
                handlers.AddRange(DockerToolsCommandHandler.All(engine, o.Docker.AllowOperations, () => DateTimeOffset.UtcNow));
            }
            var (sqlLoopInstance, coordinator, syncLoop, actions) = CreateSqlServer(o.SqlServer);
            var loops = new List<Task>();
            if (sqlLoopInstance is not null)
            {
                handlers.AddRange(SqlBackupCommandHandler.All(coordinator!, () => _gateway));
                handlers.AddRange(FailoverCommandHandler.All(actions!));
                handlers.AddRange(SqlToolsCommandHandler.All(new SqlDatabaseTools(o.SqlServer.ConnectionString!)));
                if (_restoreTester is { } tester) handlers.Add(new RestoreTestCommandHandler(tester.RunAsync));
                if (_pointInTime is { } pit) handlers.Add(new PointInTimeCommandHandler(pit.RunAsync));
                loops.Add(RunSqlLoopAsync(sqlLoopInstance, ct));
            }
            var (browse, test) = ShippingFolderCommandHandler.All(new ShippingFolders(o.SqlServer.ShippingRoots ?? []));
            handlers.Add(browse);
            handlers.Add(test);
            // Mesmo sem SQL Server o agente participa como testemunha do quórum (D9).
            loops.Add(RunSyncLoopAsync(syncLoop, TimeSpan.FromSeconds(Math.Max(5, o.SqlServer.SyncIntervalSeconds)), ct));
            if (o.Peer.Port > 0) peer = await StartPeerReceiverAsync(o, syncLoop, ct);
            sqlLoop = Task.WhenAll(loops);
            cycle = new AgentCycle(engine, new CommandDispatcher(handlers, () => DateTimeOffset.UtcNow), () => DateTimeOffset.UtcNow,
                TimeSpan.FromSeconds(Math.Max(5, o.Docker.InventoryIntervalSeconds)), log: m => logger.LogWarning("{Message}", m));
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(o.HeartbeatIntervalSeconds));
        do
        {
            try
            {
                if (grpc is not null && certificates.NeedsRenewal(DateTimeOffset.UtcNow))
                {
                    await grpc.RenewCertificateAsync(certificates, ct);
                    grpc.Dispose();
                    grpc = new GrpcAgentGatewayClient(o.GrpcUrl!, certificates);
                    transport = grpc;
                    _gateway = grpc;
                    logger.LogInformation("Certificado do agente renovado.");
                }
                await sender.SendOnceAsync(transport, ct);
                // D67: o ciclo limita o Docker (tempo e pausa), então ele não segura o próximo heartbeat.
                if (cycle is not null && grpc is not null) await cycle.RunOnceAsync(grpc, grpc.LastPendingCommands, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Falha no ciclo de heartbeat; pendências mantidas na fila local.");
            }
        } while (await timer.WaitForNextTickAsync(ct));
        await sqlLoop;
        if (peer is not null) await peer.DisposeAsync();
        grpc?.Dispose();
    }

    /// <summary>Recebedor direto (SDD §23, D14): só com pasta de entrada e certificado válido para servidor.</summary>
    private async Task<PeerReceiverHost?> StartPeerReceiverAsync(AgentOptions o, SyncAgentLoop sync, CancellationToken ct)
    {
        var inbox = o.SqlServer.LocalInboxDirectory ?? o.SqlServer.InboxDirectory;
        if (string.IsNullOrWhiteSpace(inbox))
        {
            logger.LogWarning("Agent:Peer:Port definido, mas sem Agent:SqlServer:InboxDirectory; recebedor direto desligado.");
            return null;
        }
        // Certificados antigos sem serverAuth (D16) são renovados pelo ciclo de heartbeat; o recebedor relê o arquivo.
        try
        {
            var host = new PeerReceiverHost(certificates, () => sync.CurrentAssignments, inbox, string.IsNullOrWhiteSpace(o.Peer.Bind) ? "0.0.0.0" : o.Peer.Bind, o.Peer.Port);
            await host.StartAsync(ct);
            logger.LogInformation("Recebedor direto de backups (mTLS) na porta {Port}; entrega em {Inbox}.", host.Port, inbox);
            return host;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Não foi possível abrir o recebedor direto na porta {Port}.", o.Peer.Port);
            return null;
        }
    }

    /// <summary>Inventário e comandos Docker só existem no canal mTLS (SDD §13, D3).</summary>
    private DockerEngineClient? CreateDockerEngine(DockerAgentOptions d)
    {
        if (!d.Enabled) return null;
        var endpoint = string.IsNullOrWhiteSpace(d.Endpoint) ? DockerEngineClient.DefaultEndpoint : d.Endpoint;
        var uri = new Uri(endpoint);
        var present = uri.Scheme switch
        {
            "unix" => File.Exists(uri.AbsolutePath),
            "npipe" => File.Exists($@"\\.\pipe\{uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last()}"),
            _ => false
        };
        if (!present)
        {
            logger.LogInformation("Docker não encontrado em {Endpoint}; inventário Docker desativado.", endpoint);
            return null;
        }
        logger.LogInformation("Inventário Docker via {Endpoint}; operações {State}.", endpoint, d.AllowOperations ? "habilitadas" : "desabilitadas");
        return new DockerEngineClient(DockerEngineClient.CreateHttpClient(endpoint));
    }

    /// <summary>Módulo SQL Server (SDD §14): só com Agent:SqlServer:ConnectionString e BackupDirectory.</summary>
    private RestoreTester? _restoreTester;
    private PointInTimeRestorer? _pointInTime;

    private (SqlServerAgentLoop? Loop, SqlBackupCoordinator? Coordinator, SyncAgentLoop Sync, FailoverActions? Actions) CreateSqlServer(SqlServerAgentOptions s)
    {
        var probe = new TcpPrimaryProbe();
        var witnessOnly = new SyncAgentLoop(null, new BackupShipper(), null, options.Value.StateDirectory, m => logger.LogWarning("{Message}", m), probe);
        if (string.IsNullOrWhiteSpace(s.ConnectionString)) return (null, null, witnessOnly, null);
        if (string.IsNullOrWhiteSpace(s.BackupDirectory))
        {
            logger.LogError("Agent:SqlServer:BackupDirectory é obrigatório com Agent:SqlServer:ConnectionString; módulo SQL Server desligado.");
            return (null, null, witnessOnly, null);
        }
        var clock = () => DateTimeOffset.UtcNow;
        var executor = new SqlBackupExecutor(s.ConnectionString, s.BackupDirectory, s.LocalBackupDirectory);
        var transfer = string.IsNullOrWhiteSpace(s.TransferDirectory) ? null : new BackupTransfer(s.TransferDirectory);
        var coordinator = new SqlBackupCoordinator(executor, transfer, clock);
        _restoreTester = new RestoreTester(s.ConnectionString, executor);
        _pointInTime = new PointInTimeRestorer(s.ConnectionString, executor);
        var policy = new BackupPolicy(TimeOnly.TryParse(s.FullBackupAtUtc, out var at) ? at : new TimeOnly(2, 0), Math.Max(0, s.LogIntervalSeconds));
        logger.LogInformation("SQL Server monitorado; backups automáticos {State} (padrão local até chegar a política do BIM: completo às {Full} UTC, log a cada {Log} s).",
            s.AutomaticBackups ? "ligados" : "desligados", policy.FullAtUtc, policy.LogIntervalSeconds);
        if (s.AutomaticBackups && s.Databases.Length == 0)
            logger.LogWarning("Nenhum banco em Agent:SqlServer:Databases: sem backup automático (use a lista de bancos ou \"*\" para todos).");
        else if (s.AutomaticBackups)
            logger.LogInformation("Backup automático de: {Databases}.", string.Join(", ", s.Databases));
        // Sincronização (SDD §15): o mesmo agente pode ser primário de um grupo e secundário de outro.
        RestoreWorker? restorer = null;
        if (!string.IsNullOrWhiteSpace(s.InboxDirectory))
        {
            restorer = new RestoreWorker(new SqlRestoreExecutor(s.ConnectionString), s.LocalInboxDirectory ?? s.InboxDirectory, s.InboxDirectory);
            logger.LogInformation("Réplica: pasta de entrada {Inbox}.", s.LocalInboxDirectory ?? s.InboxDirectory);
        }
        var fenced = new FencedDatabases();
        var failoverSql = new SqlFailoverExecutor(s.ConnectionString);
        var shipper = new BackupShipper();
        var peerShipper = new GrpcPeerShipper(certificates);
        var sync = new SyncAgentLoop(executor, shipper, restorer, options.Value.StateDirectory, m => logger.LogWarning("{Message}", m), probe, failoverSql, fenced,
            peerShipper: peerShipper);
        // Failover (SDD §16): o tail-log passa pelo coordenador, que serializa os backups e reporta ao BIM.
        var actions = new FailoverActions(failoverSql, executor, shipper, restorer, async (db, ct) =>
        {
            if (_gateway is not { } gw) return (false, "Canal com o BIM indisponível.");
            var r = await coordinator.RunAsync(gw, db, SqlBackupKind.TailLog, null, ct);
            return (r.Succeeded, r.Error);
        }, s.BackupDirectory, peerShipper);
        return (new SqlServerAgentLoop(new SqlServerMonitor(s.ConnectionString), coordinator, policy, s.AutomaticBackups, s.Databases, clock,
            TimeSpan.FromSeconds(Math.Max(10, s.MonitorIntervalSeconds)), fenced,
            new BackupPolicySource(policy, Path.Combine(options.Value.StateDirectory, "backup-policies.json"), clock, TimeSpan.FromMinutes(1)),
            (db, ex) => logger.LogWarning(ex, "Limpeza de retenção de {Database} falhou.", db)), coordinator, sync, actions);
    }

    private async Task RunSyncLoopAsync(SyncAgentLoop loop, TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            do
            {
                try
                {
                    if (_gateway is { } gw) await loop.RunOnceAsync(gw, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Falha no ciclo de sincronização.");
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunSqlLoopAsync(SqlServerAgentLoop loop, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                try
                {
                    if (_gateway is { } gw) await loop.RunOnceAsync(gw, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Falha no ciclo do SQL Server.");
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) { }
    }

    private async Task<AgentIdentity?> EnsureEnrolledAsync(CancellationToken ct)
    {
        if (store.Load() is { } existing) return existing;

        var o = options.Value;
        if (o.ServerId == Guid.Empty || string.IsNullOrWhiteSpace(o.EnrollmentToken))
        {
            logger.LogCritical(
                "Agente não registrado. Informe Agent:ServerId e Agent:EnrollmentToken (variáveis Agent__ServerId e Agent__EnrollmentToken " +
                "ou argumentos --Agent:ServerId=... --Agent:EnrollmentToken=...).");
            return null;
        }

        var csr = string.IsNullOrWhiteSpace(o.GrpcUrl) ? null : certificates.CreatePendingCsr(Environment.MachineName);
        while (true)
        {
            try
            {
                var resp = await client.EnrollAsync(new EnrollAgentRequest(o.ServerId, o.EnrollmentToken, Version, csr), ct);
                if (resp.CertificatePem is not null && resp.CaCertificatePem is not null)
                    certificates.CompletePending(resp.CertificatePem, resp.CaCertificatePem);
                var identity = new AgentIdentity(resp.AgentId, resp.Credential);
                store.Save(identity);
                logger.LogInformation("Agente registrado com identidade {AgentId}.", resp.AgentId);
                return identity;
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning("Registro falhou ({Message}); nova tentativa em 30 s.", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        }
    }
}
