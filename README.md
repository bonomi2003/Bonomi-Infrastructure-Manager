# Bonomi Infrastructure Manager (BIM)

Plataforma da Bonomi Sistemas para gerenciar, monitorar, sincronizar e recuperar ambientes distribuídos
(servidores, Docker, SQL Server), começando pela infraestrutura do Fiado Digital.

- Especificação funcional: v1.0
- Design: [docs/SDD.md](docs/SDD.md)
- Abordagem: monólito modular + agentes, **TDD** (teste primeiro, sempre)

## Estrutura

```
src/
  Bonomi.BIM.Domain          regras de negócio puras (servidores, cadeia de LSN, sincronização, failover, alertas, auditoria)
  Bonomi.BIM.Application     casos de uso e portas
  Bonomi.BIM.Infrastructure  EF Core + PostgreSQL, repositórios, auditoria encadeada
  Bonomi.BIM.Contracts       DTOs de API e de agente
  Bonomi.BIM.Api             REST /api/v1, OpenAPI, health checks
  Bonomi.BIM.Agent           Bonomi Infrastructure Agent (.NET Worker / systemd / Windows Service)
  Bonomi.BIM.Web             React + TypeScript + Material UI
tests/
  Bonomi.BIM.UnitTests       domínio + aplicação (xUnit)
  Bonomi.BIM.Api.Tests       API via WebApplicationFactory
  Bonomi.BIM.Agent.Tests     agente (fila SQLite, métricas, dispatcher, heartbeat offline)
deploy/                      Docker Compose do BIM-01, Dockerfiles da API, Web e agente
docs/                        SDD e imagens de referência
```

## Pré-requisitos

- .NET SDK 10.0.1xx
- Node.js 22+
- Docker (para o compose)

## Testes

```bash
dotnet test                       # backend + agente
cd src/Bonomi.BIM.Web && npm ci && npm test
```

## Executar em desenvolvimento

```bash
# API em http://localhost:8080 (banco em memória)
dotnet run --project src/Bonomi.BIM.Api

# Frontend em http://localhost:5173 (proxy para a API)
cd src/Bonomi.BIM.Web
npm install
npm run dev
```

Entre com o SuperAdmin de desenvolvimento: **admin@bim.local / Admin@Bim-2026**
(em `Development` a MFA não é exigida; em produção, perfis administrativos precisam cadastrar o autenticador no primeiro acesso).

Cadastrar um servidor e registrar um agente (PowerShell):

```powershell
$t = (Invoke-RestMethod -Method Post http://localhost:8080/api/v1/auth/login -ContentType "application/json" -Body '{"email":"admin@bim.local","password":"Admin@Bim-2026"}').accessToken
$r = Invoke-RestMethod -Method Post http://localhost:8080/api/v1/servers -Headers @{Authorization="Bearer $t"} -ContentType "application/json" -Body '{"name":"NOTEBOOK","privateIp":"10.0.0.1","environmentId":"00000000-0000-0000-0000-00000000001a"}'
dotnet run --project src/Bonomi.BIM.Agent -- --Agent:ServerId=$($r.server.id) --Agent:EnrollmentToken=$($r.enrollmentToken) --Agent:StateDirectory=.agent-state --Agent:GrpcUrl=https://localhost:8443
```

Com `Agent:GrpcUrl`, o agente gera a própria chave, recebe um certificado da CA interna no registro e envia os heartbeats pelo canal gRPC com mTLS (porta 8443). Sem ele, usa o heartbeat REST.

### Docker (sprint 3)

Pelo canal mTLS o agente também envia o inventário Docker a cada 15 s e executa start/stop/restart pedidos na tela **Containers**.
O dashboard atualiza em tempo real por SignalR (`/hubs/dashboard`).

| Opção do agente | Padrão | Uso |
| --- | --- | --- |
| `Agent:Docker:Enabled` | `true` | Lê o inventário pelo socket local do Docker (somente leitura). |
| `Agent:Docker:AllowOperations` | `false` | Precisa ser `true` para o agente executar start/stop/restart. |
| `Agent:Docker:Endpoint` | `npipe://./pipe/docker_engine` (Windows) ou `unix:///var/run/docker.sock` | Socket do Docker Engine. |

No Windows com Docker Desktop, acrescente `--Agent:Docker:AllowOperations=true` ao comando acima para testar as ações.

### SQL Server e backups (sprint 4)

Com `Agent:SqlServer:ConnectionString` o agente monitora os bancos e faz backups completos e de log com `CHECKSUM`, valida com `RESTORE VERIFYONLY`, calcula o SHA-256 e copia o arquivo para uma pasta de transferência. A tela **Bancos** mostra tamanhos, uso do limite do Express, a cadeia de backups e permite pedir backup manual (permissão `backups.run`).

| Opção do agente | Padrão | Uso |
| --- | --- | --- |
| `Agent:SqlServer:ConnectionString` | (vazio, desliga o módulo) | Conexão com a instância (precisa de permissão de backup). |
| `Agent:SqlServer:BackupDirectory` | obrigatório | Pasta onde o **SQL Server** grava os backups (caminho visto pelo serviço do SQL Server). |
| `Agent:SqlServer:LocalBackupDirectory` | igual a `BackupDirectory` | Mesma pasta vista pelo agente (use quando o SQL Server roda em container). |
| `Agent:SqlServer:TransferDirectory` | (vazio) | Destino da cópia verificada por hash. |
| `Agent:SqlServer:AutomaticBackups` | `true` | Liga o agendamento automático. |
| `Agent:SqlServer:FullBackupAtUtc` | `02:00` | Horário do backup completo diário (UTC). |
| `Agent:SqlServer:LogIntervalSeconds` | `30` | Intervalo do backup de log (somente bancos em FULL). |
| `Agent:SqlServer:MonitorIntervalSeconds` | `60` | Intervalo do inventário de bancos. |
| `Agent:SqlServer:Databases` | nenhum | Bancos com backup automático (`*` = todos). Vazio: só monitoramento e backup manual (SDD §30, D55). |

No Linux, o SQL Server grava os backups como usuário `mssql` com permissão 640. Para o agente ler os arquivos (SHA-256 e cópia), rode-o como root ou dê ao diretório de backup o grupo do agente com o bit setgid (`chgrp bim /var/opt/bim-backups && chmod 2770 /var/opt/bim-backups`): os arquivos novos herdam o grupo.

Exemplo no Windows com SQL Server Express local: `--Agent:SqlServer:ConnectionString="Server=.\SQLEXPRESS;Integrated Security=True;TrustServerCertificate=True" --Agent:SqlServer:BackupDirectory=C:\BIM\Backups --Agent:SqlServer:TransferDirectory=D:\BIM\Transfer`.

### Sincronização (sprint 5)

Na tela **Sincronização** (permissão `sync.manage`) cadastre um grupo: primário, bancos em recuperação FULL e um secundário com a **pasta de entrega**, que é a pasta de entrada do secundário como o primário a enxerga (ex.: `\\SQL-02\bim-inbox`). O primário faz um backup completo novo, envia os backups com SHA-256 conferido e o secundário restaura com `NORECOVERY` na ordem dos LSNs. Tudo continua funcionando com o BIM fora do ar.

| Opção do agente (secundário) | Padrão | Uso |
| --- | --- | --- |
| `Agent:SqlServer:InboxDirectory` | (vazio, não restaura) | Pasta de entrada como o SQL Server do secundário a vê. |
| `Agent:SqlServer:LocalInboxDirectory` | igual a `InboxDirectory` | A mesma pasta vista pelo agente (SQL Server em container). |
| `Agent:SqlServer:SyncIntervalSeconds` | `10` | Ciclo de envio (primário) e restauração (secundário). |

O secundário nunca restaura por cima de um banco `ONLINE`.

## Executar com Docker Compose (BIM-01)

```bash
cp deploy/.env.example deploy/.env   # troque as senhas
docker compose -f deploy/docker-compose.yml up -d --build
# API: http://localhost:8080   Web: http://localhost:8081   OpenAPI: http://localhost:8080/openapi/v1.json
# Gateway gRPC mTLS dos agentes: https://<BIM_GATEWAY_NAMES>:8443 (CA persistida no volume bimca)
```

## Laboratório local

Para testar tudo na sua máquina com dois SQL Server e agentes em containers, veja
[deploy/lab/LAB.md](deploy/lab/LAB.md).

## Migrações (PostgreSQL)

```bash
dotnet tool restore
ConnectionStrings__Bim="Host=localhost;Database=bim;Username=bim;Password=..." \
dotnet ef migrations add <Nome> -p src/Bonomi.BIM.Infrastructure -s src/Bonomi.BIM.Api -o Persistence/Migrations
```

## Segurança

- Usuários: ASP.NET Core Identity (`/api/v1/auth/login`), perfis da seção 17 e permissões por perfil (SDD §12).
- MFA (TOTP) obrigatória para SuperAdmin, InfrastructureAdmin, DatabaseAdmin e Approver (`Security__RequireMfaForAdmins`).
- Usuários e "Meus dados" no painel (SDD §40). Trocar perfil, senha, e-mail ou MFA encerra as sessões abertas da conta.
- Aprovação de failover por outra conta; com um só operador, o modo operador único (tela Failover, SDD §39) aceita o próprio solicitante com um código MFA.
- O primeiro SuperAdmin vem de `Bootstrap__AdminEmail` / `Bootstrap__AdminPassword`; novos usuários são criados na tela Usuários (`POST /api/v1/users`).
- Agentes: token de instalação de uso único → identidade própria + certificado de cliente emitido pela CA interna a partir de CSR (a chave nunca sai do servidor). Heartbeat por gRPC com mTLS na porta 8443; certificado de 30 dias com renovação automática; revogação imediata.
