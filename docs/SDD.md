# Bonomi Infrastructure Manager (BIM) — Software Design Document

| Item | Valor |
| --- | --- |
| Documento | SDD — Software Design Document |
| Versão | 0.1 (Incremento 1 do MVP) |
| Base | Especificação funcional e técnica v1.0 |
| Data | 2026-12-09 |
| Abordagem | Monólito modular + agentes distribuídos, desenvolvimento orientado a testes (TDD) |

---

## 1. Objetivo do documento

Traduzir a especificação v1.0 em decisões de design implementáveis, definindo:

1. A arquitetura lógica e física do BIM.
2. As fronteiras entre módulos e as responsabilidades de cada projeto da solução.
3. Os algoritmos críticos (cadeia de logs, máquina de estados da sincronização, proteção contra split-brain) com regras verificáveis por testes.
4. A estratégia de testes (TDD) e o plano de incrementos do MVP.

O SDD é um documento vivo: cada incremento atualiza as seções afetadas.

---

## 2. Escopo

### 2.1 Escopo do MVP (seção 24 da especificação)

| # | Funcionalidade | Módulo | Incremento |
| --- | --- | --- | --- |
| 1 | Cadastro de servidores e ambientes | MOD-02 | 1 |
| 2 | Instalação e registro dos agentes | MOD-03 | 1 (token) / 2 (mTLS) |
| 3 | Monitoramento de CPU, RAM e disco | MOD-02 | 1 (coleta) / 2 (histórico) |
| 4 | Dashboard centralizado | MOD-01 | 1 (esqueleto) / 3 |
| 5 | Inventário e gerenciamento básico Docker | MOD-04 | 3 |
| 6 | Monitoramento SQL Server | MOD-05 | 4 |
| 7 | Backup completo e de transações | MOD-06 | 4 |
| 8 | Transferência segura de backups | MOD-06 | 4 |
| 9 | Restauração automática dos logs | MOD-07 | 1 (domínio) / 5 |
| 10 | Monitoramento do atraso de sincronização | MOD-07 | 1 (domínio) / 5 |
| 11 | Failover manual com isolamento do primário | MOD-08 | 1 (domínio) / 6 |
| 12 | Failback e reconstrução | MOD-08 | 6 |
| 13 | Health checks de aplicações | MOD-09 | 7 |
| 14 | Alertas e incidentes | MOD-10 | 1 (avaliador) / 7 |
| 15 | Auditoria | MOD-11 | 1 (registro) / 7 |
| 16 | Testes de desastre e segurança | — | 8 |

### 2.2 Fora do MVP

MOD-12 a MOD-19 (balanceamento, deployments, automação, redes, domínios, custos, IA, multiempresa). O modelo de dados já reserva `OrganizationId`/`ProjectId`/`EnvironmentId` para não bloquear a fase 3.

---

## 3. Visão de arquitetura

### 3.1 Contexto

```mermaid
flowchart LR
  Admin[Administrador / Approver] -->|HTTPS| Web[BIM Web\nReact + TS]
  Web -->|REST + SignalR| Api[BIM Api\nASP.NET Core 10]
  Api --> Pg[(PostgreSQL\nbanco central)]
  Worker[BIM Worker\nQuartz.NET] --> Pg
  Agent1[Agent APP-01] -->|gRPC mTLS| Api
  Agent2[Agent SQL-01] -->|gRPC mTLS| Api
  Agent3[Agent SQL-02] -->|gRPC mTLS| Api
  Agent2 <-->|transferência de .trn| Agent3
  Witness[BIM Witness\nquórum] --> Api
  Agent2 --> Sql1[(SQL Server\nprimário)]
  Agent3 --> Sql2[(SQL Server\nsecundário)]
```

Princípios:

- **O BIM não está no caminho crítico das aplicações.** Se o BIM cair, aplicações e a sincronização de logs continuam (RF098, RNF022, CT011). Os agentes mantêm a rotina local (backup de log, transferência e restauração) e uma fila local em SQLite.
- **O BIM decide, o agente executa.** O agente só executa tipos de comando de uma lista fechada (RNF023). Não existe comando "shell arbitrário".
- **Segurança de dados acima de disponibilidade.** Na dúvida sobre quem tem autoridade de escrita, a promoção é bloqueada (seção 8.4 da especificação).

### 3.2 Monólito modular

Seguindo a recomendação da especificação (12), o backend central é um único deployable (`Api` + `Worker`) organizado em camadas limpas:

```
Api ──► Application ──► Domain
 │           ▲
 └──► Infrastructure (EF Core, PostgreSQL, integrações)
Contracts: DTOs compartilhados entre Api, Agent e Web (via OpenAPI)
```

| Projeto | Responsabilidade | Depende de |
| --- | --- | --- |
| `Bonomi.BIM.Domain` | Entidades, value objects, regras puras (cadeia de LSN, estados, failover) | nada |
| `Bonomi.BIM.Application` | Casos de uso, portas (interfaces de repositório, relógio, auditoria) | Domain, Contracts |
| `Bonomi.BIM.Infrastructure` | EF Core + Npgsql, repositórios, auditoria persistida | Application |
| `Bonomi.BIM.Contracts` | DTOs de API e de agente | nada |
| `Bonomi.BIM.Api` | REST `/api/v1`, OpenAPI, SignalR, autenticação | Application, Infrastructure |
| `Bonomi.BIM.Agent` | Worker Service: heartbeat, métricas, fila local, dispatcher de comandos | Contracts |
| `Bonomi.BIM.Web` | Interface administrativa (React + TS + MUI) | API REST |

Projetos previstos para incrementos seguintes (já no desenho da seção 12.2): `Worker`, `Agent.SqlServer`, `Agent.Docker`, `Agent.Linux`, `Agent.Windows`, `Failover`, `Witness`, `Integrations`. Eles só serão criados quando houver o primeiro teste que precise deles (YAGNI + TDD).

### 3.3 Implantação

```
deploy/
  docker-compose.yml   -> postgres, api, web (BIM-01)
  agent/               -> imagem e unit systemd / Windows Service do agente (incremento 2)
  witness/             -> nó de quórum independente (incremento 6)
```

O BIM-01 deve rodar fora dos servidores que ele recupera (seção 3).

### 3.4 Topologia inicial do Fiado Digital

![Arquitetura inicial do Fiado Digital](assets/arquitetura-fiado-digital.png)

| Camada | Componentes | Papel do BIM |
| --- | --- | --- |
| Borda | Cloudflare Load Balancer (HTTPS) | retirar/reinserir instância (fase 2, RF122) |
| Aplicação | APP-01, APP-02: Docker + Nginx, Fiado Digital + API, HAProxy SQL, Bonomi Agent | métricas, Docker, health checks; atualizar backend do HAProxy no failover (RF108) |
| Rede | WireGuard privada | toda comunicação agente ↔ agente e app ↔ SQL passa por ela; porta SQL nunca pública |
| Dados | SQL-01 (primário) e SQL-02 (contingência), SQL Server Express 2025, Bonomi Agent | backup/transferência/restore de logs, failover |
| Controle | BIM-01, ambiente independente | control plane; fora do caminho de dados |

O roteamento SQL das aplicações é feito pelo HAProxy local de cada APP. No failover, a etapa `UpdateRouting` envia ao agente de cada APP o comando `UpdateSqlRouting(generation, novoPrimario)`; o agente rejeita comandos com geração menor que a última aplicada. **Substituído pelo §41 (sprint 30):** quem encaminha é o próprio agente, que busca a rota no BIM.

---

## 4. Modelo de domínio (incremento 1)

### 4.1 Servidores e agentes (MOD-02, MOD-03)

```mermaid
stateDiagram-v2
  [*] --> Pending: cadastro (US001)
  Pending --> Online: agente registrado + 1º heartbeat
  Online --> Unreachable: sem heartbeat > 30 s (alerta)
  Unreachable --> Offline: sem heartbeat > 60 s (crítico)
  Unreachable --> Online: heartbeat
  Offline --> Online: heartbeat
  Online --> Maintenance: colocar em manutenção (RF020)
  Maintenance --> Online: sair da manutenção
```

Regras:

| Regra | Origem | Teste |
| --- | --- | --- |
| Servidor novo nasce `Pending` e com token de instalação temporário | US001 | `ServerTests` |
| Token é armazenado apenas como hash SHA-256, expira e é de uso único | RF023, Diretrizes | `EnrollmentTokenTests` |
| Registro gera identidade exclusiva (`AgentId`) e credencial própria | RF024 | `ServerTests` |
| Status de comunicação é derivado de `LastHeartbeatAt` e limites configuráveis (30 s / 60 s) | RF017, seção 10 | `ServerTests` |
| Agente revogado não pode enviar heartbeat nem receber comandos | RF033, CT022 | `ServerTests` |
| Servidor em manutenção não gera alertas de comunicação | RF020 | `ServerTests` |

### 4.2 Comandos de agente (RF028, RNF008, RNF023)

- `AgentCommandType` é um enum fechado. Payload é validado por tipo.
- `IdempotencyKey` é única por agente: reenviar o mesmo comando devolve o comando existente (CT021).
- Comando tem `ExpiresAt`; comando expirado não é despachado (controle de expiração de autorizações).
- Transições: `Pending → Dispatched → Running → Succeeded | Failed`; `Pending|Dispatched → Expired`; `Pending → Cancelled`. Qualquer outra transição lança `DomainException`.
- Comandos críticos (`PromoteReplica`, `FenceServer`, `RestartServer`, …) exigem `ApprovalId` válido (RF103).

### 4.3 Cadeia de backups de log (MOD-07) — núcleo do diferencial

Cada `BackupFile` carrega os metadados obtidos de `RESTORE HEADERONLY` (`FirstLsn`, `LastLsn`, `DatabaseBackupLsn`, `CheckpointLsn`, `RecoveryForkId`, `Sha256`). A validação **nunca** usa o nome do arquivo (seção 7.3).

Regras do `LogChainValidator` (baseadas nas regras de restauração do SQL Server):

1. O primeiro log aplicável após o backup completo `F` é o log `L` com `L.FirstLsn <= F.LastLsn` **e** `L.LastLsn > F.LastLsn`. Logs com `L.LastLsn <= F.LastLsn` já estão cobertos pelo completo e são ignorados.
2. Cada log seguinte `Lᵢ` deve satisfazer `Lᵢ.FirstLsn == Lᵢ₋₁.LastLsn` (continuidade).
3. Todos devem ter o mesmo `RecoveryForkId` do backup base; mudança de fork interrompe a cadeia (RF087).
4. Arquivo com checksum divergente é rejeitado (CT008) e não conta para a cadeia.
5. Lacuna (`FirstLsn > anterior.LastLsn`) → cadeia `Broken` a partir daquele ponto; nada após a lacuna é aplicado (CT009).
6. Arquivo cujo `LastLsn <= LSN já restaurado` é considerado duplicado e ignorado de forma idempotente (CT010).

O `RestorePlanner` recebe o último LSN restaurado na réplica e os arquivos disponíveis e devolve: `NextFile`, `UpToDate` ou `Blocked(motivo)`.

### 4.4 Estados da sincronização (seção 7.4)

`SynchronizationStateEvaluator` calcula o estado observado a partir de: pausa, comunicação, cadeia íntegra, atraso (`now - LastRestoredLogBackupFinishedAt`) e limites do grupo (`WarningLagSeconds` = 60, `CriticalLagSeconds` = 120).

Precedência: `FailoverInProgress` > `Rebuilding` > `Paused` > `Failed` > `Disconnected` > `Critical` (cadeia quebrada ou atraso crítico) > `Delayed` > `Initializing`/`Synchronizing` > `Healthy`.

O RPO estimado (RF095) é o `BackupFinishedAt` do último log restaurado na réplica.

### 4.5 Failover seguro e anti split-brain (MOD-08, seção 8.4)

Conceitos:

- **Generation (época):** inteiro monotônico em `ReplicationGroup`. Toda promoção incrementa a geração.
- **AuthorityLease:** registro de "quem pode escrever" para uma geração, com expiração. Um agente só aceita operar como primário se possuir lease da geração corrente (CT013: antigo primário que volta tem geração antiga → escrita continua bloqueada).
- **Quórum:** votos de nós independentes (witnesses + BIM). Promoção exige maioria estrita dos votantes configurados confirmando a indisponibilidade do primário (RF107, CT014).
- **Fencing:** prova de isolamento do antigo primário (ex.: desligamento via API do provedor, bloqueio de firewall verificado). Heartbeat, lock ou DNS não contam (seção 8.4).

`FailoverValidator` bloqueia a promoção se **qualquer** condição falhar, retornando a lista completa de motivos:

| Condição | Requisito / Teste |
| --- | --- |
| Grupo não está em failover nem pausado para rebuild | RF105 |
| Réplica alvo é membro secundário do grupo | RF097 |
| Cadeia de logs da réplica íntegra | RF104 |
| Quórum de indisponibilidade do primário atingido | RF107, CT014 |
| Fencing do primário confirmado com método aceito | RF106, CT015 |
| Aprovação presente, do perfil `Approver`, não expirada, para esta geração | RF103 |
| Modo automático só se a política estiver habilitada | RF102 |

Fluxo de referência (seção 8.2 da especificação):

![Fluxo de failover](assets/fluxo-failover.png)

Mapeamento do fluxo para o código: "Falha confirmada?" = `PrimaryFailureDetector` (múltiplas verificações, RF100); "Promoção segura?" = `FailoverValidator` (quórum + réplica + cadeia); "Obter autorização" = `FailoverApproval`; "Isolamento confirmado?" = `FencingProof` aceito. Qualquer "Não" leva a `Blocked` + alerta, nunca a promoção.

`FailoverExecution` registra etapas idempotentes (`ValidateConditions`, `FencePrimary`, `ApplyRemainingLogs`, `PromoteReplica`, `UpdateRouting`, `ValidateApplication`). Retomar uma execução interrompida pula etapas já concluídas, logo não existe segunda promoção (CT024).

### 4.6 Alertas (MOD-10)

`ThresholdEvaluator` usa janela de amostras consecutivas (anti-oscilação) com níveis `Warning`/`Critical` parametrizáveis; `AlertDeduplicator` usa chave `(regra, recurso)` para não reenviar alerta já aberto (RF133) e emite `Resolved` quando volta ao normal.

### 4.7 Auditoria (MOD-11)

Todo caso de uso que altera estado grava `AuditLog` (usuário, data UTC, origem, ação, alvo, resultado). A tabela é append-only; cada registro carrega o hash do anterior (cadeia de hash) para detectar adulteração (RNF012).

---

## 5. Interface (MOD-01)

Referência visual: protótipo em tema escuro enviado junto com a especificação.

![Protótipo do dashboard (parte 1)](assets/prototipo-dashboard-1.png)
![Protótipo do dashboard (parte 2)](assets/prototipo-dashboard-2.png)

| Elemento | Decisão |
| --- | --- |
| Layout | menu lateral fixo (Visão geral, Servidores, Containers, Bancos, Sincronização, Backups, Aplicações, Incidentes, Deployments, Auditoria, Configurações) + cabeçalho com marca BONOMI / Infrastructure Manager, notificações e usuário |
| Tema | MUI com temas escuro (padrão, fundo `#0b1220`, cartões `#131c2b`) e claro (RNF002) |
| Cores de estado | sucesso `#4ade80`, informação `#60a5fa`, alerta `#fbbf24`, crítico `#f87171` |
| Visão geral | cartões KPI (servidores online x/y, containers ativos, disponibilidade, incidentes abertos), lista de infraestrutura com barras de CPU/RAM e papel do servidor, painel de sincronização SQL (atraso, pendências, primário → secundário) e eventos recentes |
| Responsivo | menu vira drawer abaixo de 900 px (RNF001) |

### 5.1 API (incremento 1)

Base: `/api/v1`, JSON, OpenAPI em `/openapi/v1.json`, datas em UTC.

| Método | Endpoint | Caso de uso |
| --- | --- | --- |
| GET | `/servers` | listar (paginado, RNF015) |
| POST | `/servers` | cadastrar → devolve token de instalação (uma única vez) |
| GET | `/servers/{id}` | detalhe |
| POST | `/servers/{id}/maintenance` | entrar/sair de manutenção |
| POST | `/agents/enroll` | trocar token por identidade do agente |
| POST | `/agents/{id}/heartbeat` | heartbeat + métricas (incremento 2 migra para gRPC) |
| POST | `/agents/{id}/revoke` | revogar |
| GET | `/dashboard/summary` | indicadores do dashboard |
| GET | `/health/live`, `/health/ready` | health checks padronizados (seção 9) |

Operações demoradas devolvem `202` + `operationId` (seção 15).

---

## 6. Agente (incremento 1)

- .NET Worker Service (`Bonomi.BIM.Agent`).
- `HeartbeatService` (10 s) e `MetricsCollector` (15 s) via `PeriodicTimer`.
- `LocalQueue` (SQLite) persiste mensagens quando a central está fora (RF030, CT011, CT012); o `LocalQueueWorker` reenvia em ordem.
- `CommandDispatcher` resolve `IAgentCommandHandler` por `AgentCommandType`; tipo desconhecido é recusado (RNF023).

---

## 7. Segurança

| Tema | Decisão |
| --- | --- |
| Usuários | ASP.NET Core Identity + OIDC; MFA obrigatória para administradores (incremento 2) |
| Autorização | Políticas por permissão; perfis da seção 17 |
| Agentes | Incremento 1: token de agente (hash armazenado). Incremento 2: certificado individual por agente, gRPC mTLS, rotação e revogação |
| Segredos | Variáveis de ambiente / Docker secrets; nunca em texto puro |
| Comandos críticos | Aprovação + `IdempotencyKey` + `ExpiresAt` + assinatura (incremento 2) |
| Logs | Serilog com remoção de segredos |

---

## 8. Estratégia de testes (TDD)

Ciclo: **teste vermelho → implementação mínima → refatoração**, um requisito por vez. Cada teste cita o código do requisito ou cenário (RFxxx / CTxxx) no nome ou em `[Trait]`.

| Nível | Ferramenta | Foco |
| --- | --- | --- |
| Unitário (domínio) | xUnit | regras puras: LSN, estados, failover, alertas, comandos |
| Aplicação | xUnit + fakes | casos de uso, auditoria, idempotência |
| API | xUnit + `WebApplicationFactory` | contratos HTTP, status codes, fluxo cadastro → enroll → heartbeat |
| Integração | Testcontainers (PostgreSQL, SQL Server) | persistência real e comandos `BACKUP/RESTORE` (incremento 4+, exige Docker no CI) |
| Frontend | Vitest + Testing Library | componentes e páginas |
| E2E | Playwright | fluxos críticos (incremento 7) |
| Desastre | cenários CT001–CT025 em ambiente de homologação | incremento 8 |

Mapa dos cenários obrigatórios já cobertos no domínio (incremento 1): CT008, CT009, CT010, CT013, CT014, CT015, CT021, CT022, CT024.

---

## 9. Plano de incrementos (sprints de 2 semanas)

| Sprint | Entrega | Critério de pronto |
| --- | --- | --- |
| 1 | Solução, domínio núcleo, cadastro de servidores, enroll por token, heartbeat REST, dashboard esqueleto, Docker Compose | testes verdes, compose sobe |
| 2 | Identity/OIDC/MFA, gRPC mTLS para agentes, fila SQLite, histórico de métricas | agente revogado rejeitado no canal TLS |
| 3 | Dashboard em tempo real (SignalR), inventário/ações Docker | start/stop/restart auditados |
| 4 | Agent.SqlServer: monitoramento, backups completo/log com CHECKSUM, transferência + SHA-256 | Testcontainers SQL Server |
| 5 | Sincronização: inicialização, restore contínuo, atraso, pausa/retomada | CT006–CT010, CT012 |
| 6 | Failover manual com witness, fencing, aprovação; failback | CT013–CT017, CT024 |
| 7 | Health checks de aplicações, alertas (e-mail, Telegram, webhook), incidentes, auditoria UI | US006 |
| 8 | Testes de desastre, pentest interno, homologação Fiado Digital | metas da seção 23 medidas |

---

## 10. Status do incremento 1

| Item | Situação |
| --- | --- |
| Testes de domínio e aplicação | 97 verdes |
| Testes de API | 11 verdes |
| Testes do agente | 11 verdes |
| Testes do frontend | 18 verdes |
| Cenários CT cobertos por teste | CT006 (estado), CT008, CT009, CT010, CT011, CT012, CT013, CT014, CT015, CT016, CT021, CT022, CT024 |
| Fluxo ponta a ponta verificado | cadastro → token → agente registra → heartbeat com métricas reais → dashboard `Online` |
| Pendências conhecidas | heartbeats reenviados da fila local usam o horário de recebimento (incluir `CollectedAt` no sprint 2); compose não testado em Docker neste ambiente |

## 11. Decisões e riscos

| ID | Decisão / risco | Tratamento |
| --- | --- | --- |
| D1 | Heartbeat REST no incremento 1, gRPC mTLS no 2 | contratos em `Contracts` independem do transporte |
| D2 | Testes de API usam EF InMemory; PostgreSQL real via Testcontainers no CI | ambiente de build atual não tem Docker |
| R1 | Log a cada 30 s gera ~2.880 arquivos/dia por banco | retenção e limpeza preservando cadeias (seção 6.6) |
| R2 | Fencing depende da API do provedor das VPS | provedor e método a definir com a Bonomi antes do sprint 6 |
| R3 | SQL Server Express não tem Agent | agendamento pelo próprio agente BIM (BackgroundService) |

## 12. Sprint 2 — Autenticação, MFA e métricas (parte 1)

### 12.1 Usuários e perfis (RNF004, RNF005, seção 17)

- ASP.NET Core Identity (`BimUser : IdentityUser<Guid>`) no mesmo PostgreSQL, com endpoints `/api/v1/auth/*` (`MapIdentityApi`): `login`, `refresh`, `manage/info`, `manage/2fa`.
- Rotas de autocadastro e recuperação de senha por e-mail (`register`, `forgotPassword`, `resetPassword`, `confirmEmail`, `resendConfirmationEmail`) ficam **bloqueadas** (404): usuários são criados apenas por SuperAdmin em `POST /api/v1/users`.
- Tokens bearer do Identity (expiração curta + refresh token).
- O primeiro SuperAdmin é criado na inicialização a partir de `Bootstrap:AdminEmail` / `Bootstrap:AdminPassword` (variáveis de ambiente), somente se não houver usuários.
- A chave `X-Api-Key` do incremento 1 é removida.

### 12.2 Permissões

Autorização por permissão, derivada do perfil (`RolePermissions`, função pura testada):

| Permissão | Perfis |
| --- | --- |
| `servers.read` | todos |
| `servers.write` (cadastro, manutenção) | SuperAdmin, InfrastructureAdmin |
| `agents.revoke` | SuperAdmin, InfrastructureAdmin |
| `users.manage` | SuperAdmin |
| `audit.read` | SuperAdmin, Auditor |

### 12.3 MFA obrigatória para administradores

- Perfis administrativos: SuperAdmin, InfrastructureAdmin, DatabaseAdmin, Approver.
- Um usuário com perfil administrativo só acessa rotas protegidas se o login tiver sido feito com segundo fator (claim `amr=mfa`, emitida pelo Identity no login com TOTP). Sem isso, a API responde 403 com `mfa_required`; as rotas `/auth/manage/*` continuam acessíveis para que ele cadastre o autenticador.
- `Security:RequireMfaForAdmins` = `true` por padrão; `false` apenas em `Development`.

### 12.4 Métricas

- `MetricsPayload.CollectedAt`: a amostra guarda o horário de coleta do agente (aceito se estiver entre 24 h atrás e 1 min à frente do relógio do BIM; senão, usa o horário de recebimento). Corrige a pendência do incremento 1 para heartbeats reenviados da fila local.
- Coleta de CPU e memória no Windows via `GetSystemTimes` e `GlobalMemoryStatusEx` (cálculo isolado em função pura testada).

### 12.5 Canal gRPC com mTLS para agentes (RF025, RF033, Diretrizes da seção 17)

```mermaid
sequenceDiagram
  participant A as Agente
  participant API as BIM Api (REST :8080)
  participant G as AgentGateway gRPC (:8443 mTLS)
  A->>A: gera chave ECDSA P-256 + CSR (CN = servidor)
  A->>API: POST /agents/enroll (token de uso único + CSR)
  API->>API: CA interna assina certificado (CN = agentId, EKU clientAuth, 30 dias)
  API-->>A: agentId, certificado, CA raiz
  A->>G: Heartbeat (TLS 1.3, certificado do cliente)
  G->>G: valida cadeia na CA interna + thumbprint ativo do agente
  A->>G: RenewCertificate (CSR) antes de expirar
```

| Item | Decisão |
| --- | --- |
| CA interna | `AgentCertificateAuthority`; chave ECDSA P-384; persistida em `AgentGateway:CaPath` (PFX protegido por senha). Sem caminho configurado (dev/teste), CA efêmera em memória. |
| Certificado do agente | Emitido a partir de CSR; a chave privada nunca sai do servidor monitorado. CN = `agentId`, EKU `clientAuth`, validade de 30 dias. |
| Vínculo | `ServerAgent.CertificateThumbprint` (SHA-256) e `CertificateExpiresAt`. Só o thumbprint vigente é aceito: certificado antigo após rotação e qualquer certificado de agente revogado são recusados (CT022). |
| Rotação | `RenewCertificate` autenticado pelo certificado atual; o agente renova quando faltam menos de 7 dias. |
| Endpoint | Porta dedicada (`AgentGateway:Port`, padrão 8443), somente HTTP/2 + TLS, `ClientCertificateMode.RequireCertificate`; o serviço gRPC só responde nessa porta. |
| Certificado do servidor | `AgentGateway:ServerCertificatePath` ou, se ausente, emitido pela CA interna para `AgentGateway:ServerNames`. O agente confia apenas na CA recebida no registro (pinning). |
| Compatibilidade | O heartbeat REST continua para agentes registrados sem CSR. Comandos e inventário Docker existem apenas no canal mTLS (§13); a remoção do REST passa para o sprint 4 (D3). |

## 13. Sprint 3 — Tempo real e Docker

Escopo: RF003, RF010, RF034, RF035, RF036, RF037, RF039, RF040 e as diretrizes da seção 17 sobre o socket Docker. Ficam para os próximos sprints: logs de containers (RF038), volumes e redes (RF041), falhas recorrentes (RF042), stacks Compose (RF043) e os itens RF044–RF048.

### 13.1 Fluxo de uma ação em container

```mermaid
sequenceDiagram
  participant U as Usuário (web)
  participant API as BIM Api
  participant H as DashboardHub (SignalR)
  participant G as AgentGateway (mTLS)
  participant A as Agente
  participant D as Docker Engine
  U->>API: POST /api/v1/docker/containers/{id}/restart (Idempotency-Key)
  API->>API: valida permissão docker.operate, estado do container e agente ativo
  API->>API: cria AgentCommand RestartContainer (validade 5 min) + auditoria "Requested"
  API-->>U: 202 { operationId, status: Pending }
  API->>H: commandChanged
  A->>G: Heartbeat → pending_commands = 1
  A->>G: PullCommands → comando (Dispatched)
  A->>D: POST /containers/{id}/restart (socket local)
  A->>G: ReportCommandResult (Succeeded | Failed)
  A->>G: ReportInventory (estado atualizado)
  G->>API: auditoria do resultado
  API->>H: commandChanged + containersChanged
  H-->>U: tela atualiza sem recarregar
```

### 13.2 Inventário Docker (RF035, RF036, RF037, RF040)

| Item | Decisão |
| --- | --- |
| Coleta | O agente lê o Docker Engine pelo socket local (`/var/run/docker.sock` ou `npipe://./pipe/docker_engine`), nunca por TCP. Lista todos os containers a cada 15 s (seção 16) e logo após cada ação. CPU e memória vêm de `/containers/{id}/stats?stream=false`, só para containers em execução. |
| Envio | `ReportInventory` no canal gRPC mTLS. O lote substitui o inventário anterior do servidor. |
| Reconciliação | Função pura `DockerInventory.Reconcile`: casa os containers pelo `ContainerId` (64 hex). Container já conhecido mantém o identificador interno (`Guid`), container novo recebe um identificador novo e container que sumiu do lote é removido. Limite de 500 containers por servidor. |
| Validação | `ContainerId` precisa ser hexadecimal de 12 a 64 caracteres. Estado desconhecido vira `Unknown`. Nome e imagem são truncados nos limites da coluna. |
| Exposição | `GET /api/v1/docker/containers?serverId=` e `GET /api/v1/docker/containers/{id}` (`servers.read`). O resumo do dashboard ganha `containersRunning` e `containersStopped` (RF003). |

### 13.3 Ações start/stop/restart (RF039, RF034, RNF008, RNF023)

| Regra | Requisito | Teste |
| --- | --- | --- |
| Start só a partir de `Created` ou `Exited`; Stop só de `Running`, `Paused` ou `Restarting`; Restart de `Running`, `Paused`, `Exited` ou `Created`. Fora disso a API responde 409. | RF039 | `ContainerActionRulesTests` |
| A ação vira um `AgentCommand` de tipo fechado (`StartContainer`, `StopContainer`, `RestartContainer`) com payload `{"containerId": "<64 hex>"}` e validade de 5 minutos. | RNF023 | `DockerServiceTests` |
| O cabeçalho `Idempotency-Key` é opcional. Repetir a mesma chave devolve a mesma operação, sem novo comando (CT021). | RNF008 | `DockerServiceTests` |
| Agente revogado ou sem certificado mTLS não recebe comandos; a API responde 409. | RF033 | `DockerServiceTests` |
| Auditoria em dois momentos: `docker.container.<ação>` com resultado `Requested` (usuário e origem) e depois `Success` ou `Failed` (agente). | Seção 17 | `DockerServiceTests`, `DockerApiTests` |
| O agente só recebe comandos dele mesmo. Um resultado de comando de outro agente é recusado (`PermissionDenied`). Um resultado repetido de comando já finalizado é ignorado. | RF033 | `DockerServiceTests` |
| Histórico: `GET /api/v1/docker/operations?serverId=` e `GET /api/v1/docker/operations/{id}`. | RF034 | `DockerApiTests` |
| Resposta 202 no formato da seção 15: `{ operationId, status, operationType, message }`. | Seção 15 | `DockerApiTests` |

Permissão nova `docker.operate`: SuperAdmin, InfrastructureAdmin e DevOps (seção 17: "Deployments e contêineres").

### 13.4 Privilégios do agente (seção 17)

- `Agent:Docker:Enabled` (padrão `true`): coleta de inventário, somente leitura.
- `Agent:Docker:AllowOperations` (padrão `false`): só com essa opção o agente registra os executores de start/stop/restart. Sem ela, o comando é respondido como `Failed` com o motivo, e a tentativa fica auditada.
- O `containerId` do payload é validado de novo no agente (hexadecimal) antes de montar a URL do Docker Engine.
- A separação completa em um processo executor com privilégios próprios fica registrada como risco R4.

### 13.5 Tempo real (RF010)

| Item | Decisão |
| --- | --- |
| Hub | `DashboardHub` em `/hubs/dashboard`, com a política `servers.read`, que inclui a MFA de administradores. |
| Autenticação | O token bearer vai em `access_token` na query string, aceito só para caminhos `/hubs/*`, porque o navegador não envia cabeçalho no WebSocket. |
| Eventos | `serverChanged(ServerDto)` em heartbeat, cadastro, manutenção e revogação; `containersChanged(serverId)` após inventário; `commandChanged(OperationDto)` a cada transição de comando. |
| Abstração | `IRealtimeNotifier` na camada Application; a implementação com `IHubContext` fica na Api. Os testes de unidade usam um notificador em memória. |
| Frontend | `@microsoft/signalr` com reconexão automática. Cada evento recarrega o recurso afetado. O polling de 15 s continua como reserva quando a conexão cai. |

### 13.6 Decisões e riscos do sprint 3

| ID | Decisão / risco | Tratamento |
| --- | --- | --- |
| D3 | Comandos e inventário só no canal gRPC mTLS | o heartbeat REST fica restrito a métricas e sai no sprint 4 |
| D4 | Cliente do Docker Engine próprio (HTTP sobre socket), sem SDK de terceiros | só 5 chamadas; menos dependências no agente |
| R4 | O mesmo processo do agente coleta e executa ações Docker | `AllowOperations` desligado por padrão; executor separado avaliado no sprint 7 |

### 13.7 Status do sprint 3

| Item | Situação |
| --- | --- |
| Testes de domínio e aplicação | 189 verdes (inventário, regras de ação, DockerService, permissões) |
| Testes de API | 41 verdes (gRPC inventário/comandos, REST Docker, SignalR, 409/403/404, migrações sem pendências) |
| Testes do agente | 44 verdes (cliente do Docker Engine, socket Unix real, executores, ciclo de comandos) |
| Testes do frontend | 51 verdes |
| Fluxo ponta a ponta verificado | agente real com Docker Engine simulado no socket Unix → inventário na tela Containers → "Iniciar" → comando executado pelo agente → tela atualizada ao vivo |
| Correção | as colunas do certificado do agente (sprint 2) não tinham migração; incluídas em `AddDockerAndAgentCertificates`, e um teste agora falha se o modelo divergir das migrações |
| Pendências | logs (RF038), volumes e redes (RF041), stacks (RF043); compose ainda não executado em Docker neste ambiente |

## 14. Sprint 4 — SQL Server: monitoramento e backups

Escopo: RF049–RF055, RF058, RF062, RF064, RF066, RF068, RF069, RF070 (cópia local verificada), RF075, RF076 e a entidade BackupFile (seção 13.4 da especificação). Ficam para os próximos sprints: backup diferencial e mensal (RF065), política central editável pela tela (RF063/RF067, hoje na configuração do agente), S3 (RF071), retenção (RF072), restauração (sprint 5), consultas de maior consumo, bloqueios e deadlocks (RF056, RF057).

### 14.1 Componentes

```mermaid
flowchart LR
  subgraph SQL-01
    A[Agente] --> M[SqlServerMonitor]
    A --> S[BackupScheduler]
    S --> E[SqlBackupExecutor]
    E -->|BACKUP ... WITH CHECKSUM| DB[(SQL Server)]
    E -->|RESTORE VERIFYONLY| DB
    E -->|msdb.dbo.backupset| DB
    E --> T[BackupTransfer + SHA-256]
  end
  A -->|ReportDatabases / ReportBackup (gRPC mTLS)| BIM[BIM Api]
  BIM --> H[DashboardHub]
```

O projeto novo `Bonomi.BIM.Agent.SqlServer` concentra o acesso ao SQL Server (`Microsoft.Data.SqlClient`). O agente só o carrega quando `Agent:SqlServer:ConnectionString` está definido.

### 14.2 Monitoramento (RF049–RF055, RF058, RF062)

| Item | Fonte | Decisão |
| --- | --- | --- |
| Instância, versão e edição | `SERVERPROPERTY('ProductVersion'/'Edition'/'EngineEdition')` | EngineEdition 4 = Express |
| Bancos, estado e modelo de recuperação | `sys.databases` | os bancos de sistema ficam de fora, exceto quando listados em `Agent:SqlServer:Databases` |
| Tamanho de dados e de log | `sys.master_files` (páginas de 8 KB) | |
| Uso do log | `sys.dm_os_performance_counters` (`Log File(s) Used Size (KB)`) | |
| Conexões ativas | `sys.dm_exec_sessions` por `database_id` | |
| Limite do Express (10 GB de dados por banco) | função pura `ExpressLimits.Evaluate` | `Warning` a partir de 80%, `Critical` a partir de 95% (RF062) |
| Envio | `ReportDatabases` a cada 60 s (seção 16: "Disco 60 s") | reconciliação por (servidor, instância, nome), mesma lógica do inventário Docker |

### 14.3 Backups (RF064, RF066, RF068, RF069, RF075)

- Comandos: `BACKUP DATABASE [db] TO DISK = @path WITH CHECKSUM, INIT` e `BACKUP LOG [db] TO DISK = @path WITH CHECKSUM, INIT`. O nome do banco só é aceito se existir em `sys.databases`, e é escapado com `]]`. O caminho é montado pelo agente: `{BackupDirectory}/{db}/{db}_{FULL|LOG}_{yyyyMMddHHmmssfff}_{8 hex}.{bak|trn}`, sempre único.
- Depois do backup: `RESTORE VERIFYONLY FROM DISK = @path WITH CHECKSUM` (RF069). Os metadados vêm do `msdb.dbo.backupset` ligado a `backupmediafamily.physical_device_name = @path`: `first_lsn`, `last_lsn`, `checkpoint_lsn`, `database_backup_lsn`, `backup_set_uuid`, `first_recovery_fork_guid`, `last_recovery_fork_guid`, início, fim e tamanho (RF075).
- SHA-256 do arquivo calculado em streaming e transmitido com os metadados.
- Agendamento pelo agente (risco R3: o Express não tem SQL Agent). A função pura `BackupScheduler.Due` recebe a política, o último backup de cada tipo e o relógio. Ela devolve os backups vencidos: completo diário no horário configurado (padrão 02:00 UTC), log a cada `LogIntervalSeconds` (padrão 30 s), e sempre um completo antes do primeiro log. O log só vale para banco em recuperação `FULL`.
- Execução manual (RF068): `POST /api/v1/databases/{id}/backups` com `{ "type": "Full" | "Log" }` cria o `AgentCommand` `BackupFull`/`BackupLog` e responde 202. A permissão nova `backups.run` vale para SuperAdmin, InfrastructureAdmin e DatabaseAdmin. A ação é auditada como `database.backup.full|log`.
- Um backup com falha também é reportado (`Status = Failed`, com a mensagem) e auditado.

### 14.4 Transferência (RF070, primeira etapa)

`Agent:SqlServer:TransferDirectory` (opcional) aponta para um diretório montado, como um compartilhamento da réplica ou um disco externo. A cópia vai para um arquivo temporário, o SHA-256 é recalculado no destino e o arquivo só é renomeado para o nome final quando o hash confere. Se o hash diverge, a cópia é apagada e o backup fica `TransferFailed`. A transferência entre agentes pelo canal mTLS entra no sprint 5, junto com a restauração contínua.

### 14.5 Cadeia de backups (RF076)

Função pura `BackupChainAnalyzer.Analyze` sobre os backups `Verified` de um banco, ordenados por `FirstLsn`:

| Regra | Resultado |
| --- | --- |
| Sem backup completo | `NoFullBackup` |
| Para logs consecutivos, `log[n].FirstLsn == log[n-1].LastLsn` | senão `Broken`, com `BrokenAfterLsn` |
| O primeiro log depois do último completo precisa cobrir o completo: `FirstLsn <= full.LastLsn < LastLsn` | senão `Broken` |
| `RecoveryForkId` igual ao do completo | senão `ForkMismatch` |
| Tudo certo | `Healthy`, com `RecoveryPoint` = fim do último log (ou do completo) |

O resultado aparece em `GET /api/v1/databases` e no detalhe. A mesma lista vira `BackupFileMetadata` para o `RestorePlanner` do sprint 5.

### 14.6 API e tempo real

| Método | Endpoint | Permissão |
| --- | --- | --- |
| GET | `/api/v1/databases?serverId=` | `servers.read` |
| GET | `/api/v1/databases/{id}` | `servers.read` |
| GET | `/api/v1/databases/{id}/backups?take=` | `servers.read` |
| POST | `/api/v1/databases/{id}/backups` | `backups.run` |

Novos eventos no hub: `databasesChanged(serverId)` e `backupRecorded(BackupDto)`.

### 14.7 Estratégia de testes

| Camada | Testes |
| --- | --- |
| Domínio | `ExpressLimitsTests`, `BackupChainAnalyzerTests`, `BackupSchedulerTests`, reconciliação de bancos |
| Aplicação | `DatabaseServiceTests` (inventário, backup reportado, comando manual, auditoria, cadeia) |
| API | gRPC `ReportDatabases`/`ReportBackup`, REST, 403 para Viewer, 409 para log em banco SIMPLE |
| Agente com SQL Server real | `Testcontainers.MsSql` (SQL Server 2022 Express): monitor, backup completo e de log com CHECKSUM, LSNs encadeados de verdade, VERIFYONLY, nome de banco malicioso recusado |
| Transferência | hash conferido, arquivo corrompido recusado |
| Frontend | tela Bancos |

### 14.8 Persistência das chaves de sessão

Os tokens bearer do Identity são protegidos pelo Data Protection do ASP.NET Core. Sem configuração, as chaves ficam dentro do container e recriar a API desconectava todos os usuários (achado no teste ponta a ponta). Com `DataProtection:KeysDirectory` as chaves ficam em disco; o compose monta o volume `bimkeys` em `/var/lib/bim/keys`. Teste: `DataProtectionTests` (token emitido antes do restart continua válido depois).

### 14.9 Status do sprint 4

| Item | Situação |
| --- | --- |
| Testes de domínio e aplicação | 233 verdes (limites do Express, cadeia de LSN, agendador, DatabaseService, permissões) |
| Testes de API | 48 verdes (gRPC de bancos e backups, REST, LSN de 25 dígitos, 403/409, eventos do hub, sessão após restart) |
| Testes do agente | 47 verdes (comando de backup manual, ciclo de comandos) |
| Testes do agente SQL Server | 22 verdes, incluindo SQL Server 2022 Express real via Testcontainers |
| Testes do frontend | 60 verdes |
| Docker Compose | executado pela primeira vez: PostgreSQL 17, quatro migrações aplicadas, `/health/ready` saudável, web servida pelo nginx |
| Fluxo ponta a ponta verificado | compose + SQL Server real + agente local por mTLS: monitor, backup completo e de log automáticos a cada 30 s, cópia com hash conferido, cadeia "Íntegra" na tela Bancos, backup completo manual pela tela com confirmação, histórico com LSNs |
| Correções | sessão sobrevivendo a restart (14.8); `libgssapi-krb5-2` na imagem da API (o Npgsql registrava erro ao sondar GSSAPI) |
| Observação | bancos criados no SQL Server Express nascem com `AUTO_CLOSE` ligado; com o banco fechado, o log em uso não é informado (fica em branco). Sinalizar `AUTO_CLOSE` como alerta é candidato a sprint futuro |
| Pendências | diferencial/mensal (RF065), política editável na tela (RF063/RF067), S3 (RF071), retenção (RF072), consultas pesadas, bloqueios e deadlocks (RF056, RF057) |

## 15. Sprint 5 — Sincronização: inicialização, restore contínuo, atraso, pausa e retomada

Escopo: RF079–RF092, RF094–RF098 e os cenários CT006–CT010 e CT012 (critério de pronto do sprint, seção 9). Ficam para depois: reconstrução de réplica pela tela (RF093, sprint 6 junto com o failback), transporte agente a agente pelo canal mTLS (ver decisão D6), alertas por e-mail/Telegram (sprint 7; aqui o estado vira `Critical`, é auditado e aparece na tela).

### 15.1 Princípio: o caminho de dados não passa pelo BIM

O BIM central só **configura** e **observa**. Backup, envio e restauração acontecem entre os agentes e continuam funcionando com o BIM fora do ar (RF098, CT011). O agente guarda a última configuração recebida em disco; o estado da réplica vem do próprio SQL Server (`msdb.dbo.restorehistory` + `backupset`), então reiniciar o agente não perde nada (CT012).

```mermaid
flowchart LR
  subgraph SQL-01 [SQL-01 primário]
    B[Backup FULL/LOG + manifesto] --> S[Shipper]
  end
  subgraph SQL-02 [SQL-02 secundário]
    I[(Pasta de entrada)] --> R[RestoreWorker]
    R -->|RESTORE ... NORECOVERY, CHECKSUM| DB2[(Banco RESTORING)]
  end
  S -->|cópia .partial → SHA-256 → rename → manifesto| I
  BIM[BIM Api] -.atribuições.-> SQL-01
  BIM -.atribuições.-> SQL-02
  SQL-02 -.estado + histórico.-> BIM
```

### 15.2 Decisão D6: transporte por pasta de entrega

Cada secundário tem uma **pasta de entrada**. O primário a enxerga como um caminho de rede (compartilhamento SMB/NFS, ex.: `\\SQL-02\bim-inbox`), informado no cadastro do grupo (`ShippingPath`). O transporte agente a agente pelo canal mTLS, previsto no SDD §14.4, fica para um sprint posterior: exige que o agente abra uma porta de escuta e valide certificados entre pares, e a pasta de entrega já cumpre RF085/RF086/RF098 com integridade garantida por hash e por `CHECKSUM`.

Formato da entrega, por banco: `{pasta}/{banco}/{arquivo}` + `{arquivo}.json` (manifesto). A cópia vai para `.partial`, o SHA-256 é conferido no destino, o arquivo é renomeado e só então o manifesto é gravado (gravação atômica). Arquivo sem manifesto é ignorado: ainda está chegando.

Manifesto: banco, tipo, `backup_set_uuid`, `first_lsn`, `last_lsn`, `database_backup_lsn`, fork, início/fim, tamanho e SHA-256.

### 15.3 Modelo

| Entidade | Campos novos | Regra |
| --- | --- | --- |
| `ReplicationGroup` (já existia no domínio) | `Databases` (lista de nomes, RF081), `IsPaused` | persistida agora em `replication_groups`; pausar/retomar é idempotente e auditado |
| `ReplicationMember` | `ShippingPath` (secundário) | RF082: vários secundários por grupo |
| `ReplicaState` (novo, `replication_states`) | grupo, membro, banco, estado do SQL (`RESTORING`…), `RestoredLsn`, `LastRestoredBackupFinishedAt`, pendências, motivo de bloqueio, `ReportedAt` | um por (membro, banco) |
| `ReplicationOperation` (novo, `replication_operations`) | grupo, membro, banco, tipo (`Restore`, `Rejected`, `Initialize`), arquivo, LSNs, resultado, mensagem, horário | idempotente por (membro, `backup_set_uuid`, tipo) (CT010) |

Estado de cada réplica: `SynchronizationStateEvaluator` (sprint 1) com os dados do relatório. `SecondaryReachable = false` quando o último relatório tem mais de `3 × intervalo + 30 s` (Disconnected). Estado do grupo = o pior entre as réplicas. Atraso = agora − fim do último backup restaurado (RF089), ponto de recuperação = esse mesmo horário (RF095). Limites padrão: alerta 120 s, crítico 600 s (RF096, configuráveis no cadastro).

### 15.4 Agente: atribuições

`GetSyncAssignments` (gRPC) devolve, para o agente que pergunta, o papel em cada grupo: **primário** (bancos + destinos) ou **secundário** (bancos + pausado). A resposta é gravada em `{StateDirectory}/sync-assignments.json` e usada se o BIM não responder (RF098).

Primário: a cada ciclo, o `Shipper` envia para cada destino os backups verificados do banco desde o completo mais recente que ainda não estejam lá (decide pela existência do manifesto no destino, então é idempotente e retomável, CT006/CT007). Ao criar o grupo, o BIM enfileira um `BackupFull` para cada banco, que vira a base da réplica (RF083).

Secundário (`RestoreWorker`), por banco e por ciclo:

1. Lê os manifestos da pasta de entrada. Confere o SHA-256 (cache por nome+tamanho). Divergência → arquivo movido para `rejected/`, operação `Rejected` reportada (CT008, RF091).
2. Consulta o SQL Server: banco inexistente → **inicialização**: escolhe o completo mais recente, `RESTORE HEADERONLY` confirma os LSNs do manifesto, `RESTORE FILELISTONLY` dá os nomes lógicos, `RESTORE DATABASE ... WITH NORECOVERY, CHECKSUM, MOVE` para o diretório padrão da instância.
3. Banco existente e `ONLINE` → **bloqueado**: nunca restaura por cima de banco em uso (RF097). Só segue se o banco estiver `RESTORING`.
4. `RESTORING` → LSN atual = `last_lsn` do último restore (`restorehistory` → `backupset`). `RestorePlanner.Plan` decide a fila: só logs com `FirstLsn <= atual < LastLsn`, em ordem (RF087/RF088). Lacuna → `Blocked/MissingLog`, nada é aplicado (CT009). Arquivo já aplicado é ignorado (CT010).
5. Cada log: `RESTORE HEADERONLY` confere LSNs, depois `RESTORE LOG ... WITH NORECOVERY, CHECKSUM`.
6. Pausado → não aplica nada, só reporta (RF092).
7. `ReportSyncStatus` com o retrato de cada banco e as últimas restaurações do `restorehistory`. Se o BIM estiver fora, o próximo ciclo manda de novo (o servidor deduplica).

Backups automáticos e manuais pulam bancos que não estão `ONLINE` (o secundário em `RESTORING` não gera backup próprio).

### 15.5 API

| Método | Endpoint | Permissão |
| --- | --- | --- |
| GET | `/api/v1/sync-groups` | `servers.read` |
| GET | `/api/v1/sync-groups/{id}` (réplicas, atraso, ponto de recuperação) | `servers.read` |
| GET | `/api/v1/sync-groups/{id}/operations?take=` (RF094) | `servers.read` |
| POST | `/api/v1/sync-groups` | `sync.manage` |
| POST | `/api/v1/sync-groups/{id}/pause` e `/resume` | `sync.manage` |

Permissão nova `sync.manage`: SuperAdmin, InfrastructureAdmin, DatabaseAdmin. Validações no cadastro (US003): primário e secundários existentes e distintos, bancos existentes no primário em recuperação `FULL`, versão do secundário igual ou maior que a do primário, limites coerentes. Evento novo no hub: `syncChanged(groupId)`.

### 15.6 Estratégia de testes

| Camada | Testes |
| --- | --- |
| Domínio | grupo (bancos, pausa, caminhos), avaliação de réplica (desconectada, bloqueada, atraso), operação idempotente |
| Aplicação | `SyncServiceTests`: cadastro e validações, `BackupFull` inicial enfileirado, atribuições por agente, relatório idempotente (CT010), pausa/retomada auditada |
| API | REST + gRPC, 403 sem `sync.manage`, migração sem pendência |
| Agente (sem SQL) | `Shipper`: entrega atômica, retomada após destino indisponível (CT006/CT007); manifesto; cache de atribuições com BIM fora |
| Agente com SQL Server real | inicialização com `NORECOVERY`, logs em ordem, arquivo corrompido rejeitado (CT008), lacuna bloqueia (CT009), reenvio não duplica (CT010), novo `RestoreWorker` continua do LSN do SQL (CT012), recusa banco `ONLINE` |
| Ponta a ponta | dois SQL Server reais, pasta de entrega compartilhada, tela Sincronização |

### 15.7 Status do sprint 5

| Item | Situação |
| --- | --- |
| Testes de domínio e aplicação | 281 verdes (grupo, réplica, histórico idempotente, SyncService, permissão `sync.manage`) |
| Testes de API | 57 verdes (REST, gRPC de atribuições e estado, LSN de 25 dígitos, 403, hub, auditoria concorrente em PostgreSQL real) |
| Testes do agente SQL Server | 39 verdes: inicialização com NORECOVERY, logs em ordem, CT008 (rejeitado e reenviado), CT009 (lacuna bloqueia), CT010 (sem duplicar), CT012 (continua do msdb), RF097 (recusa banco ONLINE), pausa, envio idempotente e retomado (CT006/CT007), atribuições em cache com o BIM fora (CT011) |
| Testes do frontend | 84 verdes (tela Sincronização) |
| Ponta a ponta | compose + dois SQL Server 2022 Express + dois agentes por mTLS. Grupo criado pela tela, réplica saudável 12 s depois, atraso de 15–40 s com log a cada 30 s. BIM desligado por 95 s: o primário seguiu com os backups e o secundário restaurou 4 logs; ao voltar, os 11 backups do período chegaram em ordem. Ao final, `RESTORE ... WITH RECOVERY` no secundário mostrou as mesmas 96 linhas do primário |
| Correções achadas no ponta a ponta | (1) dois agentes se registrando juntos geravam a mesma sequência na auditoria e um recebia HTTP 500: a cauda da cadeia agora é serializada por lock consultivo no PostgreSQL, e o horário entra no hash truncado em microssegundos (senão a cadeia lida do PostgreSQL não conferia); (2) com o BIM fora do ar o agente parava os backups: inventário e resultados agora ficam em fila e são enviados quando ele volta |
| CI do PR #4 | os testes com SQL Server real falhavam no GitHub (runner não root não lia os backups 640 do usuário mssql); o diretório montado usa setgid. Reproduzido com usuário não root |
| Pendências | reconstrução de réplica pela tela (RF093, sprint 6), transporte agente a agente por mTLS (D6), alertas externos (sprint 7), retenção da pasta de entrada (RF072) |

---

## 16. Sprint 6 — Failover manual com quórum, fencing e aprovação; failback

Escopo: RF099–RF101, RF103–RF112, RF114, RF093 (reconstrução) e os cenários CT013–CT017 e CT024 (critério de pronto, seção 9). Ficam para depois: failover automático (RF102: a política existe no domínio, mas o grupo nasce e permanece `Manual`; ver D10), simulações guiadas (RF113: o laboratório `deploy/lab` cumpre o papel por ora), fencing pela API do provedor (D7) e validação HTTP da aplicação (sprint 7, junto com os health checks).

### 16.1 Visão geral

Três operações críticas, todas com o mesmo ciclo **pedir → aprovar → executar**, etapas persistidas e idempotentes:

| Operação | Quando | Resultado |
| --- | --- | --- |
| **Failover** (não planejado) | primário fora do ar | secundário promovido; antigo primário fica `Fenced` |
| **Troca planejada** (RF111) | os dois no ar, ex.: retorno ao servidor original | papéis invertidos sem perda de dados; o antigo primário vira secundário na hora |
| **Reconstrução** (RF093, RF110) | antigo primário `Fenced` voltou | cópia preservada, banco recriado a partir do novo primário, sincronização restabelecida |

```mermaid
stateDiagram-v2
  [*] --> AwaitingApproval: pedido validado
  AwaitingApproval --> Running: aprovado e executado
  AwaitingApproval --> Cancelled: cancelado ou aprovação expirada
  Running --> Blocked: etapa falhou
  Blocked --> Running: retomar (refaz a etapa que falhou)
  Running --> Succeeded: última etapa concluída
```

### 16.2 Quórum e detecção (RF099, RF100, RF107, CT014)

Votantes configurados do grupo: o **BIM** + cada **secundário** + cada **testemunha** (witness). Testemunha é qualquer servidor com agente cadastrado, de preferência em outro datacenter (D9: não há binário separado; o agente ganha o papel `Witness` nas atribuições). Mínimo de 3 votantes (`QuorumEvaluator`).

- Cada membro tem um `SqlEndpoint` (`host:porta`) como os outros agentes o enxergam.
- Agentes secundários e testemunhas testam o `SqlEndpoint` do primário a cada ciclo (conexão TCP, 3 s). Só votam "indisponível" após **3 falhas seguidas** (RF100, múltiplas verificações); um sucesso zera a contagem.
- O voto do BIM: indisponível se o agente do primário está sem heartbeat há mais de 30 s **ou** o próprio agente do primário relata que não alcança o SQL Server.
- Votos valem por 60 s. Quórum = maioria estrita dos votantes configurados (ex.: 2 de 3). Sem quórum, o failover não planejado é bloqueado.

### 16.3 Fencing (RF106, CT015) — decisão D7

Métodos aceitos (seção 8.4): `ProviderPowerOff`, `NetworkIsolationVerified`, `SqlServiceStoppedAndFirewalled` e, na troca planejada, `TailLogBackupNoRecovery`. Heartbeat, DNS e lock continuam recusados.

- **Failover não planejado:** o operador declara o método e descreve a evidência (mínimo de 10 caracteres, ex.: "VPS desligada no painel do provedor às 21:40"). A declaração fica no pedido, na aprovação e na auditoria. A integração com a API do provedor fica para depois (D7).
- **Segunda barreira (CT013):** quando o antigo primário volta e seu agente recebe o papel `Fenced`, ele mesmo põe os bancos do grupo em `READ_ONLY WITH ROLLBACK IMMEDIATE` (derruba inclusive conexões já abertas) e não envia mais nada. Ele também deixa de fazer backups desses bancos. A escrita continua bloqueada até a reconstrução.
- **Troca planejada:** o fencing é o próprio agente do primário executando `BACKUP LOG ... WITH NORECOVERY` (tail-log): o banco vai para `RESTORING`, nenhuma conexão escreve mais, e o último log é enviado ao alvo. Sem perda de dados.

### 16.4 Etapas

| Etapa | Failover | Troca planejada | Quem executa |
| --- | --- | --- | --- |
| `ValidateConditions` | quórum, réplica íntegra, fencing declarado, aprovação válida | primário e alvo no ar, réplica íntegra, aprovação | BIM |
| `FencePrimary` | registra a prova declarada | tail-log `NORECOVERY` + envio | BIM / agente do primário |
| `ApplyRemainingLogs` | aplica tudo o que chegou na pasta de entrada (ignora pausa) | aplica até o LSN do tail-log, senão falha | agente do alvo |
| `PromoteReplica` | geração +1, papéis trocados no BIM, depois `RESTORE DATABASE ... WITH RECOVERY` | idem; antigo primário vira `Secondary` | BIM + agente do alvo |
| `UpdateRouting` | endpoint de escrita do grupo passa a ser o do novo primário (D8) | idem | BIM |
| `ValidateApplication` | bancos `ONLINE` e `READ_WRITE` no novo primário | idem | agente do novo primário |
| `RecordResult` | RPO e RTO observados (RF114) | idem | BIM |

Reconstrução: `ValidateConditions` (membro `Fenced`, agente no ar, aprovação) → `PreserveFormerPrimary` (`BACKUP DATABASE ... COPY_ONLY, CHECKSUM` em `preserved/` e depois `DROP DATABASE`; a cópia guarda as transações divergentes, seção 8.5) → `ReinitializeReplica` (membro vira `Secondary` com a pasta de entrega informada; `BackupFull` enfileirado no novo primário) → `ValidateSynchronization` (todas as réplicas do membro restaurando, sem bloqueio) → `RecordResult`.

**Idempotência e retomada (CT024, RF112):** cada etapa que envolve agente cria um `AgentCommand` com chave `failover:{operação}:{etapa}`; o orquestrador (serviço em segundo plano na API, a cada 2 s) só avança quando o comando termina. Os comandos são idempotentes no agente (`RESTORE ... WITH RECOVERY` em banco já `ONLINE` não faz nada; `Promote` no domínio com a mesma geração base devolve a mesma autoridade). Se a API cair no meio, ela retoma da etapa pendente e não promove de novo. Etapa com falha deixa a operação `Blocked`; "retomar" refaz só essa etapa.

**Antes da promoção, geração primeiro:** o BIM incrementa a geração e marca o antigo primário `Fenced` *antes* de mandar o `RECOVERY`. Assim, em nenhum instante o BIM reconhece dois primários (RF105).

### 16.5 Aprovação (RF103)

- Permissões novas: `failover.request` (SuperAdmin, InfrastructureAdmin, DatabaseAdmin) e `failover.approve` (SuperAdmin, Approver).
- Quatro olhos: quem aprova não pode ser quem pediu.
- A aprovação vale 15 minutos e é para a geração em que foi dada (`FailoverValidator` já recusa aprovação vencida ou de outra geração).
- Pedido, aprovação, execução, cada etapa, retomada e cancelamento são auditados.

### 16.6 RPO e RTO (RF095, RF114, US004)

- **Estimativa antes de pedir:** ponto de recuperação da réplica (fim do último backup restaurado) e o último backup conhecido do primário; a diferença é a perda potencial mostrada na tela.
- **Observado:** RTO = fim − início da execução; RPO = último backup do primário conhecido pelo BIM − ponto de recuperação alcançado após `ApplyRemainingLogs` (zero na troca planejada).

### 16.7 Roteamento — decisão D8

O BIM guarda o `SqlEndpoint` de cada membro e publica o **endpoint de escrita** do grupo (`GET /api/v1/sync-groups/{id}` traz `writeEndpoint`), com evento `syncChanged` no hub. A integração com DNS, proxy ou string de conexão da aplicação entra com o módulo de aplicações (sprint 7), consumindo esse endpoint.

### 16.8 Agente

- Atribuições ganham `Generation`, `MemberRole` (`Primary`, `Secondary`, `Fenced`, `Witness`) e `PrimaryEndpoint`.
- O agente guarda a maior geração vista por grupo e ignora uma atribuição de geração menor (cache antigo não reverte papel).
- Relatório de estado ganha `SqlReachable` (primário) e `Probes` (votos de secundários e testemunhas).
- Comandos novos (lista fechada, RNF023): `FenceServer` (tail-log), `RestoreLog` (aplicar pendências), `PromoteReplica`, `ValidatePrimary`, `RebuildReplica` (preservar + remover). Os críticos exigem a aprovação da operação.
- Posição de restauração passa a vir de `sys.master_files.redo_start_lsn` (vale também para um banco que virou `RESTORING` por tail-log, sem histórico de restauração).

### 16.9 API

| Método | Endpoint | Permissão |
| --- | --- | --- |
| PUT | `/api/v1/sync-groups/{id}/failover-settings` (testemunhas, `SqlEndpoint` de cada membro) | `sync.manage` |
| GET | `/api/v1/sync-groups/{id}/quorum` | `servers.read` |
| POST | `/api/v1/failovers/validate` (estimativa de RPO e motivos de bloqueio) | `failover.request` |
| POST | `/api/v1/failovers` (failover ou troca planejada) | `failover.request` |
| POST | `/api/v1/failbacks` (reconstrução do antigo primário) | `failover.request` |
| GET | `/api/v1/failovers?groupId=` e `/api/v1/failovers/{id}` (com etapas) | `servers.read` |
| POST | `/api/v1/failovers/{id}/approve` | `failover.approve` |
| POST | `/api/v1/failovers/{id}/execute` → 202 | `failover.request` |
| POST | `/api/v1/failovers/{id}/resume` e `/cancel` | `failover.request` |

Evento novo no hub: `failoverChanged(id)`.

### 16.10 Estratégia de testes

| Camada | Testes |
| --- | --- |
| Domínio | ciclo da operação (aprovar, executar, bloquear, retomar, cancelar), quatro olhos, aprovação expirada, troca planejada sem quórum mas com tail-log, reconstrução, geração e papéis |
| Aplicação | pedido bloqueado sem quórum (CT014) ou sem fencing (CT015); orquestrador avança só com comando concluído; reinício no meio não repete a promoção (CT024); votos e quórum |
| API | REST, 403 sem `failover.approve`, aprovador = solicitante recusado, gRPC com votos, migração |
| Agente com SQL Server real | tail-log deixa o banco `RESTORING` e a posição vem do `redo_start_lsn`; promoção `WITH RECOVERY` idempotente; antigo primário `Fenced` fica `READ_ONLY` e recusa escrita (CT013); preservação + remoção; sonda TCP |
| Ponta a ponta (laboratório) | parar o SQL-01 → quórum (BIM + SQL-02 + testemunha) → aprovação por outro usuário → SQL-02 promovido com os dados (CT016); SQL-01 volta e fica somente leitura (CT013); reconstrução e troca planejada de volta (CT017) |

### 16.11 Decisões

| Id | Decisão | Motivo |
| --- | --- | --- |
| D7 | Fencing não planejado declarado pelo operador com evidência + auto-isolamento do antigo primário | API do provedor varia; a declaração auditada com quatro olhos e a segunda barreira no agente cobrem a seção 8.4 até a integração |
| D8 | Roteamento publicado pelo BIM, integração com DNS/proxy no sprint 7 | depende do cadastro de aplicações |
| D9 | Testemunha = agente com papel `Witness` | reaproveita mTLS, cadastro e revogação; nenhum serviço novo para instalar |
| D10 | Failover automático fora do sprint 6 | exige detecção madura e testes de desastre (sprint 8) |

### 16.12 Achados da implementação e do laboratório

| Achado | Correção | Teste |
| --- | --- | --- |
| `BACKUP LOG ... NORECOVERY` falha com "Exclusive access could not be obtained" enquanto há conexões (a aplicação e o pool) | tail-log em `SINGLE_USER WITH ROLLBACK IMMEDIATE`; se falhar, volta a `MULTI_USER`; a promoção sempre termina com `SET MULTI_USER` (a opção viaja no log) | `FailoverSqlTests` com duas instâncias |
| O primeiro log do novo primário começa no fork antigo e termina no novo: o planejador recusava como `RecoveryForkMismatch` | manifesto e `BackupFileMetadata` levam `FirstRecoveryForkId`; um log que começa no fork atual atravessa para o novo | `RestorePlannerTests`, troca planejada ida e volta real |
| Laço de sincronização e comando `RestoreLog` rodando juntos: durante um `RESTORE` o `redo_start_lsn` some e o comando concluía "sem restauração" | `RestoreWorker` serializa as execuções | `RestoreWorkerConcurrencyTests` |
| Com o SQL do primário parado, listar backups lançava exceção antes do relatório: o BIM nunca votava | o primário relata `SqlReachable` antes de enviar arquivos e não envia sem SQL | `FailoverAgentLoopTests` |
| Reconstrução depois de várias trocas: arquivos antigos na pasta de entrada (outra linhagem) inicializavam a réplica e a cadeia parava em `MissingLog` | `RebuildReplica` limpa a pasta de entrada do banco (mantém `rejected/`); `ValidateSynchronization` bloqueia na hora se a cadeia quebrar | `FailoverAgentLoopTests`, `FailoverServiceTests` |

Resultado no laboratório (roteiro `deploy/lab/failover_e2e.py`): troca planejada ida e volta com RPO 0 e RTO de cerca de 40 s; failover não planejado com quórum 3/2 (BIM, SQL-02, testemunha), RTO de cerca de 25 s; SQL-01 religado fica `READ_ONLY` em segundos (CT013); reconstrução em cerca de 25 s e volta planejada ao SQL-01.

Observações:
- No failover não planejado o RPO mostrado é medido contra o último backup de log conhecido do primário. O que foi gravado depois dele não chegou à réplica e fica na cópia `preserved/*_DIVERGENTE_*.bak` feita na reconstrução (até um intervalo de log, 30 s no laboratório).
- O endpoint de escrita muda junto com a geração, antes do `RECOVERY` terminar; a aplicação vê alguns segundos de "in the middle of a restore", nunca dois primários.
- O RTO da troca planejada é dominado pelo intervalo de busca de comandos dos agentes; reduzir é trabalho do sprint 7.
- O `IDENTITY` pula 1000 depois de cada troca (cache de identidade do SQL Server); não é perda de dados.

---

## 17. Sprint 7 — Aplicações e health checks, alertas, incidentes e auditoria

Escopo: RF115–RF121, RF123–RF128, RF130–RF139, US006 e a validação HTTP da aplicação no failover que o sprint 6 deixou para cá. Ficam para depois: WhatsApp (RF129, D13), retirada de instância do balanceamento (RF122, depende do MOD-12, fora do MVP) e integração do endpoint de escrita com DNS/proxy (D8 continua: o BIM publica o endpoint, a aplicação lê).

### 17.1 Aplicações e health checks (MOD-09)

```mermaid
classDiagram
  class Application { Name; EnvironmentId; Description; SyncGroupId?; Dependencies[] }
  class HealthEndpoint { Kind live|ready|startup|dependencies; Url; ExpectedStatus; TimeoutMs; SlowMs; IntervalSeconds; AuthHeader? }
  class HealthCheckResult { At; Up; StatusCode; DurationMs; Error; CertificateExpiresAt? }
  class MaintenanceWindow { StartsAt; EndsAt; Reason; CreatedBy }
  Application "1" --> "*" HealthEndpoint
  HealthEndpoint "1" --> "*" HealthCheckResult
  Application "1" --> "*" MaintenanceWindow
```

- **Quem verifica (D11):** o próprio BIM, num serviço em segundo plano (`HealthCheckWorker`), a cada `IntervalSeconds` (padrão 15 s, seção 16). As aplicações do MVP têm endpoints alcançáveis pelo BIM; checagem a partir do agente (endpoints privados) fica para quando aparecer o caso.
- **Resultado:** `Up` se o status HTTP é o esperado (padrão 200) dentro do timeout. Guarda duração, código, erro e, em HTTPS, a data de expiração do certificado lida no handshake (RF119). Certificado inválido conta como falha (`Up=false`, erro "certificado inválido").
- **Estado do endpoint:** `Healthy`, `Degraded` (respondeu, mas acima de `SlowMs` em 3 checagens seguidas, RF125), `Down` (falhas consecutivas, RF117), `Maintenance` (janela ativa, RF123), `Unknown`. O estado da aplicação é o pior entre `ready` e `live`; `dependencies` só informa (RF120: a seção 9 manda que banco fora afete o readiness, não o liveness).
- **Histórico de indisponibilidade (RF121):** períodos `Down` consolidados (`OutageRecord`: início, fim, duração, causa = último erro).
- **Disponibilidade (RF124):** por período (24 h, 7 d, 30 d) = 1 − (tempo em `Down` fora de manutenção / tempo observado). Tempo em manutenção não conta.
- **Retenção:** resultados brutos por 7 dias; os períodos de indisponibilidade ficam.
- **Failover (pendência do sprint 6):** se o grupo de sincronização tem aplicações ligadas, `ValidateApplication` também espera até 2 min o `ready` de todas ficar `Healthy` depois da troca; senão a operação fica `Blocked` com o motivo e pode ser retomada.

### 17.2 Regras de alerta (RF126, RF127)

Regras persistidas e editáveis, criadas com os valores da seção 10 da especificação:

| Chave | Fonte | Alerta | Crítico | Janela |
| --- | --- | --- | --- | --- |
| `cpu.sustained` | amostras do heartbeat | 75 % | 90 % | 4 amostras |
| `memory.used` | idem | 80 % | 95 % | 4 |
| `disk.used` | idem | 75 % | 90 % | 1 |
| `agent.silence` | segundos desde o último heartbeat | 30 s | 60 s | 1 |
| `sync.lag` | maior atraso do grupo | 60 s | 120 s | 2 |
| `health.failures` | falhas consecutivas do endpoint | 2 | 3 | 1 |
| `ssl.expiry` | dias para vencer (escala invertida) | 30 d | 7 d | 1 |
| `sqlexpress.usage` | % do limite de 10 GB | 70 % | 90 % | 1 |
| `backup.failure` | backups com falha desde o último sucesso | 1 | 3 | 1 |

- Cada regra tem `Enabled`, níveis, janela e canais. Escala invertida (`LowerIsWorse`) para `ssl.expiry`.
- O `AlertEvaluator` (segundo plano, a cada 15 s) lê as fontes, calcula o nível por (regra, recurso) com `ThresholdEvaluator` e grava o `AlertState`. O estado persistido é o que evita duplicar notificação depois de reiniciar a API (RF133).
- Recurso em manutenção (aplicação com janela ativa, servidor em `Maintenance`) não gera alerta.

### 17.3 Incidentes (RF132, RF134–RF139)

```mermaid
stateDiagram-v2
  [*] --> Open: alerta levantado
  Open --> Acknowledged: alguém assume
  Open --> Resolved: todos os alertas voltaram ao normal (automático)
  Acknowledged --> Resolved: automático ou manual com nota
  Resolved --> [*]
```

- **Abertura automática (RF134):** transição `Raised` abre incidente. **Agrupamento (RF132):** se já há incidente aberto para o mesmo recurso raiz (servidor, aplicação ou grupo), o alerta entra nele em vez de abrir outro.
- **Severidade** = maior nível entre os alertas ativos do incidente; `Escalated` atualiza e notifica.
- **Encerramento (RF137):** automático quando todos os alertas do incidente voltam ao normal (notifica a recuperação, US006); manual por quem tem `incidents.manage`, com nota obrigatória.
- **Responsável e ações (RF135, RF136):** atribuir, assumir e anotar viram entradas na linha do tempo do incidente, com autor e horário (e auditoria).
- **Causa raiz (RF138):** texto livre ao encerrar + relatório gerado com a linha do tempo, alertas, duração, MTTA e MTTR (Markdown para baixar).
- **Indicadores (RF139):** MTTA (abertura → reconhecimento), MTTR (abertura → resolução) e disponibilidade das aplicações, por período.

### 17.4 Notificações (RF128, RF130, RF131, RF133)

| Canal | Configuração | Envio |
| --- | --- | --- |
| E-mail | SMTP host, porta, TLS, usuário, senha, remetente, destinatários | MailKit |
| Telegram | token do bot, chat id | `POST https://api.telegram.org/bot{token}/sendMessage` |
| Webhook | URL HTTPS, segredo | JSON com assinatura `X-BIM-Signature: sha256=HMAC(segredo, corpo)` |

- Disparos: incidente aberto, escalado, recuperado/encerrado. Nada para `Deescalated` nem para alertas que entram num incidente já notificado no mesmo nível (sem ruído).
- **Caixa de saída:** cada notificação vira uma `NotificationDelivery` (`Pending` → `Sent` | `Failed`) com até 5 tentativas e espera crescente; um canal fora do ar não atrasa os outros nem o avaliador.
- **Segredos** (senha SMTP, token do bot, segredo do webhook) cifrados com Data Protection, nunca devolvidos pela API (só "configurado").
- "Enviar teste" por canal.

### 17.5 Auditoria (MOD-11)

Tela com filtros (ator, ação, alvo, período), paginação por sequência, selo de integridade da cadeia (RNF012) e exportação CSV. A API passa a aceitar filtros e cursor; a verificação da cadeia continua completa (checkpoints assinados ficam para o sprint 8, junto com o pentest).

### 17.6 API

| Método | Rota | Permissão |
| --- | --- | --- |
| GET/POST | `/api/v1/applications` | `servers.read` / `apps.manage` |
| GET/PUT/DELETE | `/api/v1/applications/{id}` | `servers.read` / `apps.manage` |
| GET | `/api/v1/applications/{id}/checks?endpointId=&take=`, `/outages`, `/availability?days=` | `servers.read` |
| POST/DELETE | `/api/v1/applications/{id}/maintenance` | `apps.manage` |
| GET/PUT | `/api/v1/alert-rules`, `/api/v1/alert-rules/{key}` | `servers.read` / `alerts.manage` |
| GET | `/api/v1/alerts` (estados ativos) | `servers.read` |
| GET/PUT, POST `/test` | `/api/v1/notification-channels/{kind}` | `alerts.manage` |
| GET | `/api/v1/incidents?status=`, `/{id}`, `/{id}/report` (Markdown), `/api/v1/incidents/metrics?days=` | `servers.read` |
| POST | `/api/v1/incidents/{id}/acknowledge`, `/assign`, `/notes`, `/resolve` | `incidents.manage` |
| GET | `/api/v1/audit?actor=&action=&target=&from=&to=&before=&take=`, `/api/v1/audit/export` (CSV) | `audit.read` |

Permissões novas: `apps.manage` (SuperAdmin, InfrastructureAdmin, DevOps), `alerts.manage` (SuperAdmin, InfrastructureAdmin), `incidents.manage` (SuperAdmin, InfrastructureAdmin, DatabaseAdmin, DevOps, Operator). Eventos novos no hub: `applicationChanged`, `incidentChanged`.

### 17.7 Estratégia de testes

| Camada | Testes |
| --- | --- |
| Domínio | estado do endpoint (falhas seguidas, lentidão, manutenção), disponibilidade e períodos de indisponibilidade, regra com escala invertida, abertura/agrupamento/escalada/resolução de incidente, MTTA/MTTR, assinatura do webhook |
| Aplicação | avaliador por fonte (heartbeat, silêncio do agente, atraso, backup, SSL, Express, health check), sem alerta em manutenção, sem duplicar depois de reiniciar, caixa de saída com novas tentativas |
| Infraestrutura | checagem HTTP real contra um servidor Kestrel de teste (200, 500, timeout, lentidão, certificado), envio para webhook e Telegram falsos (servidor HTTP local), SMTP falso |
| API | REST e permissões, segredo nunca devolvido, CSV da auditoria, migração |
| Web | Aplicações, Incidentes (linha do tempo, assumir, encerrar), Regras e canais, Auditoria |
| Laboratório | aplicação de teste com `/health/live` e `/health/ready` ligada ao `LabDb`; derrubar o SQL-01 abre incidente, o failover resolve; webhook de teste no próprio laboratório recebe as notificações |

### 17.8 Decisões

| Id | Decisão | Motivo |
| --- | --- | --- |
| D11 | Health checks executados pelo BIM | endpoints do MVP são públicos; evita mais carga e configuração nos agentes |
| D12 | Incidentes agrupados por recurso raiz | atende RF132 sem correlação complexa; uma queda de servidor não vira dez incidentes |
| D13 | WhatsApp fora do sprint 7 | exige conta Business e aprovação de modelos de mensagem; o webhook cobre a integração com um provedor escolhido |
| D14 | Caixa de saída de notificações no banco | envio confiável com novas tentativas, sem perder alerta se a API reiniciar |

### 17.9 Status do sprint 7

| Item | Situação |
| --- | --- |
| Testes de domínio e aplicação | 368 verdes (estado do endpoint, disponibilidade, indisponibilidades, regras com escala invertida, incidente agrupado/escalado/encerrado, MTTA/MTTR, avaliador por fonte, manutenção suprime alertas, caixa de saída com novas tentativas) |
| Testes de infraestrutura e API | 79 verdes: checagem HTTP real contra Kestrel (200, 503, timeout, cabeçalho de autenticação, conexão recusada, certificado não confiável com validade lida), webhook com HMAC e Telegram contra servidor local, segredo cifrado com Data Protection, mapeamento EF no PostgreSQL real, REST com permissões, segredo nunca devolvido, auditoria filtrada/paginada e CSV |
| Testes do frontend | 128 verdes (telas Aplicações, Incidentes, Alertas e Auditoria) |
| Ponta a ponta (laboratório) | `deploy/lab/monitoring_e2e.py`: SQL-01 parado, o `/health/ready` do gravador cai e o incidente da aplicação abre em 50 s com webhook `opened` assinado; assumido e anotado; SQL-01 religado, a aplicação volta e o incidente encerra sozinho 15 s depois com webhook `resolved`; manutenção e auditoria conferidas |
| Correção achada nos testes de API | `EnsureRulesAsync` chamado duas vezes no mesmo escopo tentava inserir as regras padrão de novo: agora grava assim que cria |
| Observação | disco do host acima de 75 % abre incidente de disco para cada servidor do laboratório (comportamento esperado) |
| Pendências | WhatsApp (D13), cadastro de ambientes (a tela usa `VITE_ENVIRONMENT_ID`), validação HTTP da aplicação depois de failover (o incidente da aplicação já mostra a queda e a volta), retenção configurável dos resultados (fixa em 7 dias) |

---

## 18. Sprint 8 — Testes de desastre, pentest interno e homologação

Critério de pronto (seção 9): metas da seção 23 da especificação medidas em teste controlado. Escopo: retenção (RNF016 e
seção 23), detecção de falha de aplicação em até 45 s, teste de restauração em ambiente isolado (CT019), pentest interno
com correções e testes automatizados de segurança, suíte de desastre no laboratório e roteiro de homologação do Fiado
Digital. Ficam fora: CT001–CT003 e CT020 (balanceador e deployments, módulo de deployments ainda não existe), CT025
(regra de negócio do Fiado Digital), failover automático (D10) e WhatsApp (D13).

### 18.1 Metas da seção 23 e como cada uma é medida

| Meta | Valor | Medição |
| --- | --- | --- |
| Frequência de backup de log | 30 s | intervalos entre backups de log do `LabDb` (API de backups); p95 ≤ 35 s |
| RPO em condições normais | ≤ 60 s | atraso máximo da réplica amostrado a cada 5 s durante 3 min |
| RTO após decisão de promoção | ≤ 5 min | `observedRtoSeconds` do failover não planejado (CT004/CT016) |
| Detecção de falha de aplicação | ≤ 45 s | do momento em que o `/health/ready` passa a responder 503 até o incidente aberto |
| Disponibilidade da aplicação | 99,9 % | calculada pelo BIM (disponibilidade de 24 h e 7 dias); no laboratório só se verifica o cálculo |
| Retenção de auditoria | 365 dias | nenhum registro com menos de 365 dias é apagado (teste) |
| Retenção de métricas detalhadas | 30 dias | limpeza diária (teste) |
| Retenção de métricas consolidadas | 365 dias | consolidação horária (média e máximo) guardada 365 dias (teste) |

### 18.2 Retenção (RNF016)

- `server_metrics_hourly` (servidor, hora, amostras, média e máximo de CPU, memória e disco). O `RetentionWorker`
  consolida as horas completas ainda não consolidadas e apaga as amostras detalhadas com mais de 30 dias e as horas
  consolidadas com mais de 365 dias. Consolidar antes de apagar: uma hora nunca perde dado detalhado sem ter o resumo.
- Operações (comandos de agente concluídos, operações de sincronização, envios de notificação): 90 dias.
- Auditoria: nunca apagada pelo BIM antes de 365 dias; depois disso continua guardada (a cadeia de hash é verificada
  desde o início). Arquivamento com checkpoint assinado fica para depois do MVP.
- Resultados de health check: 7 dias (o suficiente para a disponibilidade de 7 dias da tela).
- Limites configuráveis em `Retention:*` (RNF018), com mínimos iguais às metas.

### 18.3 Detecção em até 45 s

Antes: health check a cada 15 s, 2 falhas seguidas para Atenção, avaliação de alertas a cada 15 s: pior caso ≈ 45 s
mais o atraso da própria aplicação (no laboratório o incidente abriu em 50 s). Agora o worker avalia os alertas logo
depois de uma rodada de checagens que mudou o estado de algum endpoint. Pior caso: 15 s até a 1ª falha + 15 s até a
2ª + avaliação imediata ≈ 30 s.

### 18.4 Teste de restauração em ambiente isolado (CT019)

Comando novo `RestoreTest` (lista fechada, RNF023), permissão `backups.run`, auditado:

1. o agente monta a cadeia a partir do msdb: último backup completo e os logs seguintes contíguos por LSN;
2. restaura em `<banco>__bim_restoretest` com `MOVE` para arquivos próprios (`NORECOVERY` + `RECOVERY` no fim) — o
   banco de produção nunca é tocado;
3. `DBCC CHECKDB` no banco restaurado;
4. apaga o banco de teste (sempre, mesmo com falha);
5. devolve o resultado: arquivos usados, ponto de recuperação, duração e resultado do CHECKDB.

`POST /api/v1/databases/{id}/restore-tests` e `GET .../restore-tests` (histórico). Na tela Bancos, botão "Testar
restauração".

### 18.5 Pentest interno

Checklist (OWASP ASVS nível 1 + diretrizes da seção 17) aplicado ao código e ao laboratório. Cada achado vira correção
com teste automatizado ou pendência registrada em `docs/PENTEST.md`:

| Área | Verificação automatizada |
| --- | --- |
| Autorização | teste que percorre todas as rotas da API e falha se alguma responder sem autenticação, fora de uma lista explícita (login, health) |
| Força bruta | limite de tentativas de login por IP (429) além do bloqueio de conta do Identity |
| SSRF | URL de health check e de webhook não pode apontar para endereço de metadados de nuvem (169.254.0.0/16) nem para endereços reservados; loopback e rede privada só com `Monitoring:AllowPrivateTargets` (padrão: permitido, pois as aplicações do MVP ficam na rede privada) |
| Cabeçalhos | `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, `Content-Security-Policy` na API e no nginx do painel |
| Segredos | segredo de canal nunca devolvido nem gravado em log/auditoria (teste) |
| Dependências | `dotnet list package --vulnerable` e `npm audit --audit-level=high` no CI |
| Agente | certificado revogado rejeitado (CT022, já coberto) e comando repetido idempotente (CT021, já coberto) |

### 18.6 Suíte de desastre no laboratório

`deploy/lab/dr_suite.py` roda os cenários em sequência e grava `dr-report.json` + resumo em Markdown com cada meta da
18.1 (medido × meta × aprovado):

| Cenário | Como |
| --- | --- |
| Frequência de log e RPO normal | observação por 3 min |
| Detecção de falha (meta 45 s) | o gravador ganha `POST /fault?seconds=N` que força 503 no `/health/ready` |
| CT005 secundário fora | parar SQL-02: primário continua gravando, alerta de atraso/agente abre |
| CT006/CT007 comunicação interrompida | pausar o agente do SQL-02: pendências acumulam; retomar: processadas em ordem |
| CT018 disco cheio | baixar o limite da regra de disco abaixo do uso atual: alerta abre; voltar: encerra |
| CT019 restauração isolada | teste de restauração do `LabDb` |
| CT004/CT016/CT023 perda do primário | parar SQL-01 e o agente dele (datacenter inteiro), failover com quórum e fencing declarado, RTO medido |
| CT017 failback | reconstrução e troca planejada de volta |

### 18.7 Homologação do Fiado Digital

`docs/HOMOLOGACAO.md`: pré-requisitos (VPS, portas, provedor para fencing), instalação do control plane e dos agentes
(Linux e Windows), cadastro das aplicações e canais, execução da suíte no ambiente de homologação e planilha de
aceite com as metas da 18.1. A execução depende do ambiente da Bonomi.

### 18.8 Decisões

| Id | Decisão | Motivo |
| --- | --- | --- |
| D15 | Auditoria não é apagada no MVP | a meta é guardar 365 dias; apagar quebraria a verificação da cadeia sem checkpoints assinados |
| D16 | Teste de restauração no mesmo servidor, banco com nome próprio | não exige servidor extra; arquivos e nome separados isolam da produção |
| D17 | Bloqueio de metadados de nuvem sempre ativo; rede privada permitida por padrão | evita o SSRF mais grave sem impedir o caso de uso principal |

### 18.9 Resultado no laboratório (2026-12-10)

`dr_suite.py` rodou dois ciclos completos seguidos no laboratório (laboratório recriado do zero, o segundo ciclo começa
com o estado deixado pelo primeiro). Os dois aprovados; valores do segundo ciclo (o primeiro ficou na mesma faixa):

| Meta | Medido | Meta | Aprovado |
| --- | --- | --- | --- |
| Frequência de backup de log (p95) | 30 s | ≤ 35 s | sim |
| RPO em condições normais (atraso máximo em 3 min) | 34 s | ≤ 60 s | sim |
| Detecção de falha de aplicação | 35,2 s (ciclo 1: 39,2 s) | ≤ 45 s | sim |
| RTO após decisão de promoção | 31 s | ≤ 5 min | sim |
| Perda real no failover não planejado | 25,2 s / 5 linhas (ciclo 1: 35,2 s / 7 linhas) | ≤ 60 s | sim |

CT005, CT006/CT007, CT018, CT019, CT004/CT016/CT023 e CT017 aprovados nos dois ciclos. A disponibilidade de 24 h
(81 %) só confere o cálculo: o laboratório tinha 23 minutos de vida e as falhas foram provocadas.

Achados da suíte (corrigidos com teste):

| Achado | Causa | Correção |
| --- | --- | --- |
| Reconstrução bloqueada (`MissingLog`) no segundo ciclo de failover | O novo primário envia a partir do penúltimo completo; um completo antigo chegou antes do completo da reconstrução e a réplica começou por ele, com uma lacuna que nunca seria preenchida | A réplica em `RESTORING` com a cadeia quebrada recomeça pelo completo mais novo que chegar (`RESTORE ... REPLACE`, nunca em banco `ONLINE`); a validação da reconstrução tolera a quebra por 2 min (`ChainBreakGrace`) |
| Teste de restauração sem completo depois do failback | O agendador olhava o último completo de qualquer encarnação do banco no msdb; depois de reconstruído e promovido, não havia completo da encarnação atual e o próximo só sairia às 02:00 | `GetLastBackupsAsync` considera só o `database_guid` atual: o servidor promovido faz o próprio completo no primeiro ciclo |
| Verificações frouxas na primeira versão da suíte | Alertas de disco que já existiam no host contavam como alerta novo | CT005 exige alerta novo de sincronização/agente; CT018 exige nível Crítico novo; a perda real é medida comparando as linhas do SQL-01 isolado com as do SQL-02 |

Observação: o "RPO observado" da operação de failover (0 s nos dois ciclos) compara só os backups que o BIM conhecia.
As gravações feitas depois do último backup de log do primário perdido não aparecem nele; a perda real medida pela
suíte (25 a 35 s) é a que vale para a meta. A tela de validação já mostra a perda potencial antes da decisão.

---

## 19. Sprint 9 — Fechamento do MVP

Os sprints 1 a 8 cobriram o plano. Ficaram lacunas do escopo do MVP (seção 24) e da política do Fiado Digital que a
homologação vai cobrar. Este sprint fecha essas lacunas antes da Fase 2.

### 19.1 Projetos e ambientes (EP03, RF009, RF015, RNF013, item 1 do MVP)

| Entidade | Campos | Regras |
| --- | --- | --- |
| `Project` (`projects`) | nome, empresa, descrição | nome único |
| `Environment` (`environments`) | projeto, nome, tipo (`Production`, `Staging`, `Development`), descrição | nome único dentro do projeto |

- O ambiente que o painel usava fixo (`VITE_ENVIRONMENT_ID`) vira o registro semeado **Fiado Digital / Produção**,
  com o mesmo id, então servidores e aplicações já cadastrados continuam válidos (migração de dados).
- Cadastrar servidor ou aplicação com um ambiente que não existe devolve 400.
- Ambiente com servidores ou aplicações não pode ser excluído (409).
- API: `GET/POST /projects`, `GET/POST/PUT/DELETE /environments` (permissão nova `environments.manage`, só SuperAdmin e
  InfrastructureAdmin; leitura com `servers.read`). Auditado.
- Painel: seletor de ambiente na barra superior (lembrado no navegador); o dashboard e Aplicações filtram pelo ambiente
  escolhido (RF009); tela Configurações → Projetos e ambientes. Incidentes, Bancos e Sincronização continuam mostrando
  tudo (os grupos de sincronização ainda não têm ambiente; fica para a Fase 2 junto com o multiempresa).
- Ambientes antigos: a migração cria um ambiente "Importado …" no projeto padrão para cada id já usado por servidores
  ou aplicações, para nenhum cadastro ficar órfão.

### 19.2 Política de backup por banco (RF063, RF065, RF067, RF072)

A política sai do arquivo do agente e passa a ser do BIM, por banco, com padrão do Fiado Digital (seção 6.6):

| Tipo | Agenda padrão | Retenção padrão |
| --- | --- | --- |
| Completo | diário às 02:00 UTC | 30 dias |
| Diferencial | a cada 6 h | 7 dias |
| Log | a cada 30 s | 7 dias |
| Mensal | dia 1 às 03:00 UTC, `COPY_ONLY` (não mexe na cadeia) | 12 meses |

- `BackupPolicy` (`backup_policies`): banco, horários e intervalos, retenções, liga/desliga por tipo. Sem registro, vale o padrão.
- O agente recebe a política junto com as atribuições do SQL Server (canal mTLS) e guarda a última recebida: com o BIM
  fora do ar, continua com ela. As opções locais (`FullBackupAtUtc`, `LogIntervalSeconds`) passam a ser só o padrão
  enquanto nenhuma política chegou.
- `BackupScheduler.Due` (função pura) ganha diferencial e mensal. O diferencial só é feito se existe completo da
  encarnação atual (§18.9).
- **Retenção que preserva a cadeia (RF072):** o agente apaga um arquivo só se ele passou da retenção **e** não é
  necessário para nenhum ponto de recuperação ainda coberto: o completo mais antigo dentro da retenção de logs, os
  diferenciais e logs depois dele ficam. A decisão é uma função pura (`RetentionPlanner`), testada antes da limpeza real.
- Tela Bancos: aba Política (editar com `backups.run`), auditada.

### 19.3 Teste de restauração periódico (RF077)

- Na política: dia da semana e horário do teste (padrão: domingo 04:00 UTC).
- O `MonitoringWorker` pede o `RestoreTest` (§18.4) quando vence, uma vez por semana por banco.
- Regra de alerta nova `restore.test.failed` (crítico na primeira falha) e incidente pelo fluxo do sprint 7.
- Histórico de testes guardado 90 dias (retenção de operações já cobre os comandos; o resultado fica no comando).

### 19.4 Pendências do pentest

- R4: `Security:Hsts` (padrão desligado; ligar quando o TLS termina no proxy) envia `Strict-Transport-Security`.
- R3: compose de produção publica a 8443 só no endereço de `BIM_AGENT_BIND` (padrão `127.0.0.1`), documentado na homologação.

### 19.5 Fora deste sprint

S3 (RF071), recuperação para ponto no tempo pela tela (RF074), logs/volumes/redes Docker (RF038, RF041), WhatsApp
(D13), criptografia de backups externos (R1) e checkpoint assinado da auditoria (R2).

### 19.6 Testes (TDD)

| Camada | Testes |
| --- | --- |
| Domínio | ambiente único por projeto; `BackupScheduler` com diferencial/mensal/encarnação; `RetentionPlanner` (cadeia preservada, completo mensal fora da cadeia, nada apagado sem completo mais novo) |
| Aplicação | servidor com ambiente inexistente recusado; exclusão bloqueada; política padrão; teste de restauração vencido gera comando uma vez |
| API | rotas novas no teste de autorização; migração semeia o ambiente com o id antigo |
| Agente SQL | diferencial e `COPY_ONLY` reais; limpeza apaga só o permitido |
| Web | seletor de ambiente filtra listas; edição da política |

### 19.7 Resultado e decisões de implementação

- **Política no agente:** `BackupPolicySource` pede a política a cada minuto (`GetBackupPolicies`, mTLS) e grava a
  última em `backup-policies.json` no diretório de estado. Um BIM antigo (sem a rpc) responde `Unimplemented` e o agente
  segue com a política local. Os bancos sem política gravada recebem o padrão da seção 6.6.
- **Limpeza (RF072):** liga por banco (`RetentionEnabled`, padrão desligado porque apagar é irreversível), roda de hora
  em hora depois dos backups e passa pelo mesmo semáforo dos backups. Apaga com `xp_delete_file` e, se o SQL não puder,
  pelo agente. Os registros dos backups apagados continuam no histórico do BIM (a limpeza dos registros fica para o
  módulo de armazenamento externo).
- **Teste semanal:** o `MonitoringWorker` confere a agenda a cada minuto; um teste por banco e por horário (chave de
  idempotência com o horário). Réplicas `RESTORING` e bancos sem completo verificado ficam de fora.
- **Alerta `restore.test.failed`:** alerta = crítico = 1 falha seguida; volta ao normal no próximo teste aprovado.
- **R3/R4:** `BIM_AGENT_BIND` e `BIM_HSTS` no `.env`; validação no roteiro de homologação.

## 20. Sprint 10 — Restauração a ponto no tempo (RF074)

Escolhida pelo usuário em 2026-12-10, depois do fechamento do MVP. O backup externo (RF071) ficou para depois: hoje a
cópia fora do servidor é feita pelo Acronis, que deve incluir as pastas de backup dos agentes e os volumes do BIM.

### 20.1 Escopo

- Restaurar um banco **como estava em uma data e hora escolhidas**, em um **banco novo** no mesmo servidor
  (ex.: `FiadoDigital_pit_20261210_0915`). O banco de produção nunca é sobrescrito nem tocado.
- Uso típico: recuperar dados apagados ou alterados por engano, comparar com produção, auditar.
- Fora do escopo: restaurar por cima do banco de produção (exige parar a aplicação e aprovação; o caminho é restaurar a
  cópia e trocar pelo failover/procedimento manual), restaurar em outro servidor, restaurar de arquivos que estejam só
  no Acronis.

### 20.2 Janela recuperável e plano (domínio, funções puras)

- `RecoveryWindow`: do completo verificado mais antigo ainda registrado até o ponto de recuperação atual da cadeia.
- `PointInTimePlanner.Plan(backups, alvo)`:
  1. Base: o completo verificado (diário ou mensal `COPY_ONLY`) mais novo com término ≤ alvo.
  2. Diferencial opcional: o verificado mais novo com término ≤ alvo e `DatabaseBackupLsn` = `CheckpointLsn` da base
     (encurta a fila de logs; o mensal não tem diferencial).
  3. Logs contíguos por LSN a partir da base/diferencial (mesma regra e mesmo fork do `RestorePlanner`), até o primeiro
     log com término ≥ alvo, que é aplicado com `STOPAT`.
  4. Recusa com motivo claro: alvo antes do primeiro completo, alvo depois do último log ("o ponto mais recente
     recuperável é …"), lacuna de log (com o intervalo da lacuna) ou mudança de fork.
- O plano é mostrado ao usuário (pré-visualização) antes de executar: arquivos, tamanho total e tempo estimado.

### 20.3 Execução no agente (comando `PointInTimeRestore`)

- Payload: banco de origem, nome do banco novo, alvo em UTC e a lista ordenada de arquivos (nome, tipo, LSNs).
  O agente só aceita nomes de arquivo sem caminho e os resolve na pasta de backup do banco.
- Antes de começar: o banco novo não pode existir; espaço livre no volume de dados ≥ tamanho do banco de origem;
  cada arquivo precisa existir (se a retenção apagou, erro com o nome do arquivo).
- `RESTORE DATABASE … WITH NORECOVERY, CHECKSUM, MOVE` (arquivos próprios), diferencial e logs com `NORECOVERY`,
  o último com `STOPAT` convertido para a hora local do SQL Server (`STOPAT` usa o relógio do servidor), depois
  `RECOVERY`, `DBCC CHECKDB` e contagem de linhas. Em caso de erro, o banco parcial é apagado.
- Validade do comando: 2 h. Um comando por vez por agente (fila existente).

### 20.4 API, permissão e auditoria

| Método | Rota | Permissão |
| --- | --- | --- |
| GET | `/databases/{id}/recovery-window` | `servers.read` |
| POST | `/databases/{id}/point-in-time/preview` | `restores.run` |
| POST | `/databases/{id}/point-in-time` (202, `Idempotency-Key`) | `restores.run` |
| GET | `/databases/{id}/point-in-time` (histórico) | `servers.read` |

- Permissão nova `restores.run` (SuperAdmin, InfrastructureAdmin, DatabaseAdmin): a cópia expõe todos os dados.
- Auditoria `database.point-in-time` com alvo, banco novo e operação; resultado no comando.

### 20.5 Tela

Bancos → ação "Restaurar a ponto no tempo": mostra a janela recuperável, recebe data e hora (no fuso do navegador,
convertidas para UTC) e o nome do banco novo (sugerido), pré-visualiza o plano e pede confirmação. O histórico mostra
situação, ponto pedido, banco criado, CHECKDB, linhas e duração.

### 20.6 Testes (TDD)

| Camada | Testes |
| --- | --- |
| Domínio | base mais nova antes do alvo; diferencial da base certa; mensal sem diferencial; log com `STOPAT`; alvo antes do primeiro completo, depois do último log, lacuna e fork recusados; janela |
| Aplicação | pré-visualização; comando com payload e auditoria; nome inválido ou já existente recusado; idempotência |
| API | permissões (DevOps não pode); rotas no teste de autorização |
| Agente SQL (SQL Server real) | linhas inseridas antes do alvo existem e as depois não; diferencial usado; arquivo ausente e banco existente recusados; banco parcial apagado na falha |
| Web | janela, sugestão de nome, pré-visualização e confirmação; histórico |

### 20.7 Resultado

- Planejador puro (`PointInTimePlanner`, 11 testes) e restaurador do agente testado em SQL Server 2022 real: linhas
  inseridas antes do ponto existem e as depois não; diferencial aplicado; arquivo ausente e banco já existente recusados;
  banco parcial apagado quando o SQL recusa um log fora de ordem.
- `STOPAT` recebe a hora convertida para o relógio do SQL Server (`DATEDIFF(MINUTE, SYSUTCDATETIME(), SYSDATETIME())`).
- Índice novo `backup_files (database_id, finished_at)` para buscar a base e os logs do intervalo.
- Homologação: cenário H11 no `docs/HOMOLOGACAO.md`.

## 21. Sprint 11 — Tela Servidores

O menu Servidores existia sem tela (o cadastro era só pela API/bootstrap). Backups e Deployments saem do menu: o
histórico de backups já está em Bancos e deployments está fora do MVP. A API já existe (§11–§12); o sprint é só web.

- **Lista** filtrada pelo ambiente do topo: nome, IP privado, finalidade, situação, agente (versão ou "aguardando
  registro"), último heartbeat e CPU/memória/disco.
- **Novo servidor** (`servers.write`): nome, hostname, IPs, ambiente, provedor, datacenter e finalidade. A resposta
  mostra uma única vez o token de registro (validade) e as variáveis do agente (`Agent__ServerId`,
  `Agent__EnrollmentToken`, `Agent__GrpcUrl`) para copiar.
- **Detalhe**: dados do servidor e as últimas amostras de métricas.
- **Manutenção** (`servers.write`) liga/desliga; **revogar agente** (`agents.revoke`) pede motivo e confirmação.
- Tempo real: `serverStatusChanged`/heartbeat atualizam a lista.
- Testes (Vitest): lista e filtro, cadastro com token e variáveis, manutenção, revogação com motivo, permissões.

### 21.1 Pedidos do teste no laboratório (10/12/2026)

O teste da tela pelo responsável gerou quatro ajustes, todos no mesmo PR.

### 21.2 Editar e remover servidor

- `PUT /servers/{id}` (`servers.write`) altera nome, hostname, IPs, ambiente, provedor, datacenter e finalidade, com as
  mesmas validações do cadastro; auditoria `server.update` com antes e depois.
- `DELETE /servers/{id}?reason=` (`servers.write`) é exclusão lógica: grava `RemovedAt`/`RemovalReason`, revoga o
  agente e apaga o token de registro. O servidor some das listas, junto com seus containers e bancos; histórico e
  auditoria (`server.remove`) ficam.
- Bloqueio (409): servidor que é membro ou testemunha de um grupo de sincronização ativo. Primeiro exclua o grupo.

### 21.3 Causa do grupo parado em "Inicializando"

O grupo do laboratório foi criado com a pasta de entrega `\\SQL-02\bim-inbox` (exemplo da tela). No Linux esse texto
não é um caminho de rede: virava uma pasta relativa dentro do container do agente, o envio "dava certo" e nada chegava
ao SQL-02, sem erro em log. Correções:

- `BackupShipper` recusa destino que não é caminho absoluto no sistema do agente (`Path.IsPathFullyQualified`) e
  registra o erro.
- A tela não sugere mais um caminho UNC; o campo ganhou **Procurar** e **Testar** (§21.5).

### 21.4 Editar pasta e excluir grupo de sincronização

- `PUT /sync-groups/{id}/members/{memberId}/shipping-path` (`sync.manage`) troca a pasta de um secundário
  (idempotente, só secundário). O primário reenvia todos os backups enviáveis para a pasta nova, porque o envio decide
  pelo manifesto no destino. Auditoria `sync.group.shipping-path` com antes e depois.
- `DELETE /sync-groups/{id}?reason=` (`sync.manage`) é exclusão lógica: o grupo some das listas e das atribuições dos
  agentes, e os mesmos bancos podem entrar num grupo novo. As cópias que já estão nos secundários ficam (RESTORING) e
  são apagadas no SQL Server por quem decidir. Auditoria `sync.group.remove`.

### 21.5 Procurar pastas e testar a gravação

- Agente: `Agent:SqlServer:ShippingRoots` lista as raízes que podem ser mostradas. Sem raízes, nada é listado. O
  comando `BrowseFolders` devolve a árvore até 3 níveis e 500 pastas (sinaliza quando corta). `TestShippingPath`
  exige caminho absoluto, cria a pasta se preciso, grava, lê e apaga um arquivo `.bim-teste-*`.
- API: `POST /servers/{id}/shipping-folders/browse` e `/test` (`sync.manage`) devolvem 202 com a operação; o resultado
  sai em `GET /operations/{id}`. O resultado de `BrowseFolders` pode ter até 60.000 caracteres (os demais, 1.000).
  Auditoria `sync.folders.browse` e `sync.path.test`.
- Web: componente `FolderPicker` no cadastro do grupo e na edição de pastas. Ele pede ao agente do **primário** (é ele
  quem grava) e espera a resposta, que chega no próximo heartbeat (~10 s).
- Laboratório: `ShippingRoots__0=/ship` nos dois agentes.
- Limite conhecido: o teste confirma que o primário grava; não confirma que o secundário enxerga a mesma pasta. Isso
  aparece no estado da réplica (pendências) poucos minutos depois.

### 21.6 Containers: remover e filtrar por servidor

- Ação `remove` (`docker.operate`) só para container parado (Exited, Created, Dead). O agente chama `DELETE
  /containers/{id}` sem `force`, então o Docker recusa um container rodando mesmo se a regra falhar. Volumes nomeados
  ficam. Confirmação na tela e auditoria `docker.container.remove`. "Editar" container continua fora: mudar imagem ou
  variáveis é recriar, o que pertence a Deployments.
- Filtro por servidor na tela (Todos ou um servidor), aplicado sobre o inventário já carregado.

### 21.7 Testes

Unitários (domínio, serviços de servidor, sincronização e Docker), agente (pastas, teste de gravação, envio recusando
caminho relativo, remoção sem force), API (editar/remover servidor, editar pasta e excluir grupo, ida e volta do
`BrowseFolders` com resultado grande, permissões de DevOps) e web (Servidores, FolderPicker, Sincronização,
Containers).

---

## 22. Sprint 12 — Failover automático (RF102)

Escolhido pelo responsável em 10/12/2026. Fecha a decisão D10: o failover não planejado passa a poder acontecer sem
pessoa no meio, **por grupo e desligado por padrão**. A regra de ouro continua (seção 4.5): na dúvida, não promove.

### 22.1 O problema que o modo manual resolvia com uma pessoa

No modo manual o operador declara o isolamento do antigo primário (D7). Sem pessoa, o BIM precisa de outra prova de
que o antigo primário **não aceita mais gravações**. Heartbeat, DNS ou lock sozinhos não servem (seção 8.4). A prova
automática combina três barreiras:

1. **Unanimidade, não maioria:** todos os votantes configurados (BIM, cada secundário, cada testemunha) dizem que o
   primário está indisponível, com votos recentes, durante o tempo de detecção inteiro. Um único voto "disponível"
   (por exemplo, o secundário ainda alcança o SQL do primário) impede o automático. No manual, maioria continua bastando.
2. **Auto-isolamento do primário (fencing por arrendamento):** o agente do primário de um grupo automático põe os bancos
   em `READ_ONLY WITH ROLLBACK IMMEDIATE` quando (a) o BIM pede (`FenceRequested`, enviado assim que há suspeita) ou
   (b) ficou mais de 30 s sem falar com o BIM **e** não alcança o SQL de nenhum secundário (está isolado). O BIM fora do
   ar sozinho não isola ninguém: o primário ainda alcança os secundários.
3. **Espera do arrendamento:** o BIM só promove quando sabe que a barreira 2 valeu: ou o agente do primário confirmou o
   isolamento (`SelfFenced` no relatório), ou está calado há mais de 120 s (30 s de arrendamento + 90 s de margem para
   o ciclo do agente isolado; ver §22.8). Método registrado: `LeaseSelfFence`, aceito **só** em operação automática.

Risco residual, documentado: o processo do agente morto (o servidor e o SQL vivos), o SQL inalcançável para todos os
votantes, mas ainda alcançável pela aplicação. Mitigações: testemunha em outro datacenter, roteamento pelo endpoint de
escrita do BIM (D8) e, no futuro, desligamento pela API do provedor (D7).

### 22.2 Política por grupo

| Campo | Padrão | Limites | Para quê |
| --- | --- | --- | --- |
| Ligado | não | | só grupos com ao menos 1 testemunha e endpoints SQL configurados |
| Tempo de detecção | 90 s | 30–900 s | unanimidade contínua antes de agir (evita queda curta de rede) |
| Perda máxima aceita | 300 s | 0–3600 s | não promove réplica mais atrasada que isso |
| Alvo preferido | nenhum | secundário do grupo | sem preferência, a réplica mais adiantada |
| Intervalo mínimo | 60 min | 10–1440 min | não repete failover automático no mesmo grupo |

Ligar o automático é uma **pré-aprovação**: exige `sync.manage` **e** `failover.approve`, é auditado
(`failover.automatic.enable/disable`) e guarda quem ligou. Depois de um failover automático o grupo **volta para
manual** (sem pingue-pongue); religar é decisão humana, normalmente após a reconstrução do antigo primário.

### 22.3 Decisão (`AutomaticFailoverDecider`, domínio puro)

A cada 5 s, para cada grupo automático, o monitor calcula um estado:

| Estado | Quando |
| --- | --- |
| `Monitoring` | primário saudável ou votos divergentes, sem bloqueio conhecido; limpa a suspeita |
| `Suspect` | unanimidade agora; grava `SuspectedSince` e pede o auto-isolamento ao primário |
| `Blocked` | alguma condição impediria o automático, com ou sem suspeita (o operador vê antes de precisar): réplica atrasada além do limite ou com cadeia quebrada, agente do alvo fora, servidor primário em manutenção, grupo pausado, operação em andamento, intervalo mínimo, sem testemunha |
| `Triggered` | unanimidade por todo o tempo de detecção + barreira 3 + nenhum bloqueio: cria a operação |

O resultado (estado, motivo, segundos que faltam) aparece na tela e na API. Bloqueio gera alerta crítico
`failover.automatic.blocked` (o operador decide o manual); disparo gera `failover.automatic.started` e o resultado.

### 22.4 Execução

Mesma operação do §16.4, com `Automatic = true`: requisitante `bim/automatico`, sem aprovação humana (a pré-aprovação
é a política), fencing `LeaseSelfFence` com evidência gerada (quem votou, há quanto tempo, como o primário se isolou).
Mesmas etapas, mesmas chaves idempotentes, mesma retomada. Se uma etapa falhar, a operação fica `Blocked` e o operador
segue pelo manual.

### 22.5 Agente

- Atribuição do primário ganha `Automatic`, `FenceRequested` e `PeerEndpoints` (SQL dos secundários).
- Auto-isolamento: os bancos entram no conjunto isolado (sem envio e sem backup), ficam `READ_ONLY` assim que o SQL
  responder, e o agente relata `SelfFenced = true`. Se a suspeita cair (falso alarme) e o papel continuar `Primary`,
  ele volta os bancos para `READ_WRITE` e relata o retorno; a auditoria registra os dois lados.
- O arrendamento é contado no relógio do próprio agente (tempo desde a última atribuição recebida), sem depender de
  relógios sincronizados.

### 22.6 API e tela

| Método | Endpoint | Permissão |
| --- | --- | --- |
| GET | `/api/v1/sync-groups/{id}/automatic-failover` (política + estado atual) | `servers.read` |
| PUT | `/api/v1/sync-groups/{id}/automatic-failover` | `sync.manage` + `failover.approve` |

Tela Failover: cartão "Failover automático" por grupo, com o liga/desliga, os campos da política, o estado ao vivo
("Monitorando", "Primário sem resposta há 40 s, promove em 50 s", "Bloqueado: réplica 12 min atrasada") e o histórico
marcando as operações automáticas.

### 22.7 Testes

| Camada | Testes |
| --- | --- |
| Domínio | decisor: unanimidade (um voto contra bloqueia), tempo de detecção, espera do arrendamento, confirmação do agente encurta a espera, perda máxima, intervalo mínimo, manutenção, pausa, alvo preferido e réplica mais adiantada; política com limites; validador aceita `LeaseSelfFence` só no automático |
| Aplicação | suspeita pede isolamento; disparo cria e executa a operação sem aprovação e volta o grupo para manual; bloqueio audita e alerta uma vez; ligar exige testemunha |
| Agente | isola ao receber `FenceRequested`; isola sozinho sem BIM e sem secundários; BIM fora com secundário alcançável não isola; falso alarme volta a `READ_WRITE` |
| API | GET/PUT da política e 403 sem `failover.approve` |
| Laboratório | `deploy/lab/auto_failover_e2e.py`: parar SQL-01 e agent01 juntos → SQL-02 promovido sozinho; parar só a rede do SQL-01 → isolado e promovido; queda de 20 s do SQL-01 → nada acontece |

### 22.8 Resultados no laboratório e ajustes

Detecção configurada em 60 s, intervalo mínimo 10 min, alvo preferido SQL-02.

| Cenário | Resultado |
| --- | --- |
| AUTO-BLIP: SQL-01 parado 20 s (2 rodadas) | nenhum failover; numa rodada a suspeita chegou a abrir (`Suspect`), o SQL-01 ficou `READ_ONLY` e voltou a `READ_WRITE` quando ela caiu |
| AUTO-LOSS: SQL-01 e agent01 parados | disparo 109 s após a falha, sem aprovação; concluído e gravador escrevendo no SQL-02 em 139 s; RTO da operação 30 s; perda real 25 s (5 linhas); grupo volta a manual; failback ok |
| AUTO-NET: SQL-01 e agent01 fora da rede (vivos, numa rede só deles) | SQL-01 em `READ_ONLY` sozinho 71 s após o corte; disparo 115 s; gravador no SQL-02 em 146 s; perda real 5 s (1 linha); ao voltar a rede o SQL-01 continua isolado; failback ok |

Achados que mudaram o desenho:

1. **Margem do arrendamento.** Com a rede cortada, cada relatório do ciclo esperava o timeout do gRPC e o ciclo passava
   de um minuto; o arrendamento só é checado no início do ciclo, e o auto-isolamento saiu 102–105 s depois do corte.
   O BIM esperava só 90 s de silêncio: com detecção curta, poderia promover antes de o antigo primário parar de gravar.
   Correções: sem atribuição fresca o ciclo não tenta mais relatórios ao BIM; o arrendamento do agente caiu para 30 s;
   o BIM espera 120 s de silêncio. Resultado: isolamento em 71 s, promoção em 115 s (44 s de folga). Um teste do
   agente garante folga mínima de 60 s entre o arrendamento e a espera do BIM.
2. **Bloqueio visível antes da falha.** Logo depois de um failover a tela dizia "Monitorando", mas o intervalo mínimo
   impediria o automático. Os bloqueios conhecidos (intervalo mínimo, sem testemunha, pausa, manutenção, réplica
   inelegível) agora aparecem como `Blocked` mesmo com o primário saudável; grupo ocupado pela própria operação não gera
   alerta.
3. **Topologia do teste de rede.** Isolar o agente junto com o SQL numa rede vazia também corta o agente do próprio SQL,
   o que não acontece num servidor real (agente e SQL na mesma máquina). O cenário cria uma rede só dos dois.

## 23. Sprint 13 — Envio de backups direto entre agentes (D6, RF085)

### 23.1 Problema

A pasta de entrega (D6, §15.2) exige que o primário enxergue a pasta de entrada do secundário por SMB/NFS. Isso
abre um compartilhamento entre servidores, depende de credenciais do sistema operacional e foi o que travou o grupo
do laboratório (caminho UNC num agente Linux, §21). Com o envio direto, o primário fala só com o agente do
secundário, pelo mesmo tipo de canal mTLS que os agentes já usam com o BIM.

### 23.2 Decisões

| # | Decisão |
| --- | --- |
| D14 | O agente pode abrir um **receptor** gRPC (HTTP/2 + TLS) na porta `Agent:Peer:Port` (padrão 8444, 0 = desligado), em `Agent:Peer:Bind`. Certificado de cliente obrigatório nos dois sentidos. |
| D15 | Confiança entre agentes = cadeia até a CA do BIM **e** thumbprint vigente fixado pelo BIM. O BIM manda, na atribuição, o thumbprint de quem pode enviar (para o secundário) e de quem recebe (para o primário). Agente revogado ou com certificado trocado perde o acesso no próximo ciclo. |
| D16 | O receptor só aceita do primário da **geração atual** do grupo. Um antigo primário isolado (geração menor) não consegue entregar nada: barreira extra contra split-brain. |
| D17 | O formato no destino é o mesmo da pasta de entrega: `{pasta}/{banco}/{arquivo}` + manifesto, `.partial`, SHA-256 conferido, rename e manifesto por último. O `RestoreWorker` não muda. O receptor grava na pasta de entrada **local** do próprio secundário (`Agent:SqlServer:InboxDirectory`, ou `LocalInboxDirectory` quando o agente a vê em outro caminho). |
| D18 | Certificados de agente passam a ter EKU `clientAuth` + `serverAuth`. Agente com certificado antigo (só `clientAuth`) renova sozinho no próximo ciclo e só então liga o receptor. |
| D19 | O modo é por membro: com `AgentEndpoint` preenchido, o envio para aquele membro é direto; sem, continua pela pasta (compatível com os grupos existentes). |

### 23.3 Protocolo (`peer_shipping.proto`)

- `Has(group_id, generation, database, file_name, sha256) → exists`: o primário pergunta antes de mandar (idempotente).
- `Ship(stream ShipChunk) → ShipReply`: a primeira mensagem traz o cabeçalho (grupo, geração, manifesto); as
  seguintes, blocos de até 256 KB. O receptor grava em `.partial`, confere tamanho e SHA-256, renomeia e grava o
  manifesto. Falha devolve o motivo e apaga o `.partial`.
- Autorização no receptor: certificado do cliente válido pela CA, `CN` = servidor primário do grupo na atribuição
  em cache, thumbprint igual ao fixado, papel local `Secondary` no grupo e geração igual. Nome de banco e de
  arquivo são validados (só os bancos do grupo, nome sem separadores de caminho).

### 23.4 Modelo e API

- `ReplicationMember.AgentEndpoint` (`host:porta` do receptor do agente daquele servidor).
- `PUT /sync-groups/{id}/failover-settings`: cada endpoint ganha `agentEndpoint` opcional.
- Cadastro do grupo e `PUT .../members/{memberId}/shipping-path`: `agentEndpoint` opcional.
- Atribuição do primário: `Targets` = [{membro, pasta, `agentEndpoint`, servidor, thumbprint}].
  Atribuição do secundário: `AllowedSenders` = [{servidor, thumbprint}] (o primário atual).
- Tela Sincronização: no cadastro/edição da réplica, "Envio: pasta compartilhada | direto entre agentes" com o
  endpoint do agente. No modo direto não há pasta: o secundário recebe na sua pasta de entrada local.
- Troca planejada no modo direto: o passo `FencePrimary` manda ao antigo primário o alvo (`ShippingTarget` com
  thumbprint e geração base) e o tail-log vai pelo receptor do alvo. Sem pasta informada, o antigo primário vira
  secundário se tiver `AgentEndpoint`; sem pasta e sem endpoint a promoção planejada é recusada.
- Reconstrução (failback) no modo direto não pede pasta. Failover não planejado continua isolando o antigo primário
  (Fenced), com ou sem endpoint.
- Tela Failover: endereço do agente de cada membro nas configurações; reconstrução sem pasta quando o membro tem
  envio direto.

### 23.5 Testes

| Camada | Testes |
| --- | --- |
| Domínio | endpoint do agente validado (`host:porta`); troca de envio auditada; atribuição monta alvos e remetentes |
| Agente | receptor grava atômico e confere hash; rejeita thumbprint desconhecido, geração antiga, banco fora do grupo e nome com caminho; `Has` evita reenvio; primário usa o envio direto quando há endpoint e a pasta quando não há; certificado sem `serverAuth` pede renovação |
| Integração | dois agentes com certificados reais da CA trocando um backup por mTLS em `localhost` |
| API | `agentEndpoint` no cadastro e nas configurações; atribuições com thumbprints |
| Laboratório | `deploy/lab/direct_shipping_e2e.py`: grupo LAB no modo direto, troca planejada ida e volta sem pasta. Passou em 2026-12-10 (RPO 0, RTO 38 s e 39 s). |

## 24. Sprint 14 — Docker completo (RF038, RF039, RF041–RF044)

### 24.1 Problema

O módulo Docker (§13) lista containers e faz start/stop/restart/remover. Para operar o dia a dia ainda falta:
ver os logs sem entrar no servidor, saber quais containers estão em loop de reinício, enxergar volumes, redes e as
stacks do Compose, e ajustar limites de CPU/memória e a política de reinício sem recriar o container.

### 24.2 Decisões

| # | Decisão |
| --- | --- |
| D20 | **Logs sob demanda**, nunca coletados continuamente: comando `ContainerLogs` com `tail` (1–2000 linhas, padrão 200) e `sinceMinutes` opcional. O agente lê `GET /containers/{id}/logs` com stdout+stderr e timestamps, separa o fluxo multiplexado (cabeçalho de 8 bytes quando não há TTY) e devolve as últimas linhas até 60 000 caracteres (o limite do resultado de uma operação). Leitura não exige `Agent:Docker:AllowOperations`. |
| D21 | Logs podem ter dados sensíveis: nova permissão `docker.logs` (Super admin, Admin de infraestrutura, DevOps e Operador). Cada leitura é auditada (`docker.container.logs`), sem guardar o conteúdo na auditoria. O resultado fica só na operação, que expira com a retenção de operações. |
| D22 | **Inventário detalhado** no mesmo ciclo de 15 s: o agente faz `inspect` de cada container (no máximo 4 em paralelo) e envia número de reinícios, política de reinício, projeto e serviço do Compose (labels `com.docker.compose.*`), portas publicadas, redes, montagens e limites de CPU (`NanoCpus`) e memória. |
| D23 | **Loop de reinício**: o BIM conta os reinícios numa janela fixa de 10 min por container. Estado `restarting` ou 3+ reinícios na janela = em loop. A regra de alerta `container.restart-loop` (alerta 3, crítico 5 reinícios) abre incidente no servidor raiz e entra na mesma deduplicação da §17. |
| D24 | **Volumes e redes sob demanda** (comando `ListDockerResources`, leitura): nome, driver, ponto de montagem/escopo, sub-rede e quais containers usam cada um. Não é persistido, porque muda pouco e o inventário já diz quem usa o quê. |
| D25 | **Stacks do Compose** são o agrupamento pelo label `com.docker.compose.project`. Ação na stack (iniciar, parar, reiniciar) = um comando por container elegível, numa única chamada auditada `docker.stack.{ação}`. O BIM não roda `docker compose` (não tem o arquivo); recriar a stack continua fora do escopo. |
| D26 | **Editar container** = `POST /containers/{id}/update`: CPUs (0,01–64), memória (6 MB–1 TB, swap = 2× a memória, como no `docker run`) e política de reinício (`no`, `always`, `unless-stopped`, `on-failure[:máx]`). Valor vazio mantém o atual: o Docker não remove limites sem recriar o container. Exige `docker.operate` e `AllowOperations` e é auditado com antes/depois. |

### 24.3 Contratos

- `ContainerReport`/`ContainerInfo` ganham: `RestartCount`, `RestartPolicy`, `ComposeProject`, `ComposeService`,
  `Ports`, `Networks`, `Mounts`, `CpuLimit` (núcleos) e `MemoryLimitBytes`. São opcionais, então um agente antigo continua funcionando.
- Novos `AgentCommandType`: `ContainerLogs`, `ListDockerResources`, `UpdateContainer`.
- API:
  - `POST /docker/containers/{id}/logs` com `{tail, sinceMinutes}` → 202 (`docker.logs`). O texto chega no resultado da operação.
  - `POST /docker/servers/{serverId}/resources` → 202 (`servers.read`), com o JSON de volumes e redes no resultado.
  - `PUT /docker/containers/{id}/settings` com `{cpus, memoryMb, restartPolicy}` → 202 (`docker.operate`).
  - `GET /docker/stacks?serverId=` → stacks com os containers e o estado agregado.
  - `POST /docker/stacks/{serverId}/{project}/{start|stop|restart}` → 202 com as operações criadas (`docker.operate`).
- `ContainerDto` ganha os campos do inventário e `RestartLoop` (bool) e `RestartsInWindow`.

### 24.4 Tela Containers

- Abas **Containers**, **Stacks**, **Volumes** e **Redes**.
- Na linha do container:
  - chip "Em loop" (vermelho) e número de reinícios;
  - Compose (projeto/serviço);
  - portas;
  - limites;
  - botões **Logs** e **Editar**.
- O diálogo de logs tem linhas (200/500/2000), "últimos N minutos", Atualizar, quebra de linha e busca simples no texto.
- O diálogo Editar traz CPUs, memória (MB) e a política de reinício, com o valor atual preenchido.
- Stacks: a lista por projeto, com os serviços e os botões Iniciar, Parar e Reiniciar.
- Volumes e Redes: o servidor e o botão Atualizar. O resultado vem do agente.

### 24.5 Testes

| Camada | Testes |
| --- | --- |
| Domínio | janela de reinícios (conta, reinicia após 10 min, `restarting` = loop); validação de CPUs, memória e política; ações da stack só em containers elegíveis |
| Agente | separação do fluxo multiplexado (stdout/stderr, quadros quebrados, TTY); corte em 60 000 caracteres mantendo o fim; `inspect` → campos do inventário; `update` monta o corpo certo; logs funcionam com `AllowOperations=false`, update não |
| Aplicação/API | permissões (`docker.logs`, `docker.operate`); auditoria; stacks agrupadas; alerta de loop abre incidente |
| Web | abas, chip de loop, diálogo de logs, edição, ações da stack |
| Laboratório | `deploy/lab/docker_e2e.py`: logs do `writer`, volumes e redes, edição conferida no `docker inspect`, container `crashloop` (sai com erro, `restart: always`) em loop em 30 s, incidente crítico em 40 s e fechado 20 s depois da remoção. Passou em 2026-12-10. |

Achado no laboratório: um container removido não é mais observado, então o alerta dele ficaria aberto para sempre. O
avaliador agora devolve ao normal os alertas de `container.restart-loop` de containers que sumiram do inventário.

## 25. Sprint 15 — Diagnóstico do SQL Server e novo banco (RF052–RF056, RF062)

### 25.1 Problema

O BIM já mostra tamanho, conexões, cadeia de backups e o limite do Express (§14). Quando o Fiado Digital fica lento,
ainda falta responder sem abrir o SSMS: que consulta pesa, quem está bloqueando quem, se houve deadlock e se algum
banco está com `AUTO_CLOSE` ligado (padrão do Express, que derruba o desempenho e esconde o uso do log). Também
falta criar um banco pelo BIM (pedido do Alcimar no sprint 11).

### 25.2 Decisões

| # | Decisão |
| --- | --- |
| D27 | **Opções do banco no inventário**: o monitor passa a mandar `is_auto_close_on`, `is_auto_shrink_on` e `page_verify_option_desc`. A regra `sqlserver.auto-close` (alerta 1) abre um alerta por banco. A correção é um comando `SetDatabaseOption` só para desligar `AUTO_CLOSE`/`AUTO_SHRINK` e ligar `PAGE_VERIFY CHECKSUM`. Nada que o BIM liga piora o banco. |
| D28 | **Bloqueios contínuos**: o monitor (60 s) soma por banco as sessões bloqueadas e a maior espera (`sys.dm_exec_requests.blocking_session_id <> 0`). A regra `sqlserver.blocking` (alerta 30 s, crítico 120 s) abre incidente no servidor. |
| D29 | **Diagnóstico sob demanda**, comando `SqlDiagnostics` com `kind`. Exige `VIEW SERVER STATE`, que o monitor já usa. |
| D29a | `queries`: as 20 consultas que mais pesam (`sys.dm_exec_query_stats`), ordenadas por CPU, duração ou leituras: execuções, médias, banco e texto (até 1 000 caracteres). |
| D29b | `blocking`: a cadeia de bloqueio agora, com a sessão que bloqueia na raiz, o login, o host, o programa, a espera e o texto. |
| D29c | `deadlocks`: os últimos 20 `xml_deadlock_report` do `system_health`: o ring buffer (imediato) e os arquivos `.xel` (`sys.fn_xe_file_target_read_file`, histórico), sem repetir. Para cada um: a hora, a vítima e os processos (spid, banco, login, comando). |
| D30 | O texto das consultas pode ter dados (literais). Nova permissão `databases.diagnose` (Super admin, Admin de infraestrutura, DBA e Operador). O pedido é auditado; o resultado fica só na operação. |
| D31 | **Novo banco** (`CreateDatabase`): nome `^[A-Za-z0-9_-]{1,100}$`, modelo de recuperação (FULL padrão) e collation opcional da lista do servidor. O agente cria e já deixa `AUTO_CLOSE OFF` e `PAGE_VERIFY CHECKSUM`. O backup completo inicial sai sozinho pelo agendador (sem completo não há cadeia). Exige a nova permissão `databases.manage` (Super admin, Admin de infraestrutura e DBA) e é auditado. O BIM nunca apaga bancos. |

### 25.3 Contratos

- `DatabaseReport`/`DatabaseInfo` ganham:
  - `AutoClose`, `AutoShrink`, `PageVerify`;
  - `BlockedSessions`, `LongestBlockSeconds`.
- Novos `AgentCommandType`: `SqlDiagnostics`, `SetDatabaseOption`, `CreateDatabase`.
- API:
  - `POST /databases/servers/{serverId}/diagnostics` com `{kind, orderBy}` → 202 (`databases.diagnose`).
  - `POST /databases/{id}/fix-options` → 202 (`databases.manage`).
  - `POST /databases/servers/{serverId}` com `{name, recoveryModel, collation}` → 202 (`databases.manage`).
- `DatabaseDto` ganha as opções, os bloqueios e `OptionWarnings` (lista em português).

### 25.4 Tela Bancos

- Botão **Novo banco**: servidor, nome, modelo de recuperação e collation.
- Na linha do banco:
  - chips "AUTO_CLOSE ligado", "AUTO_SHRINK ligado" e "PAGE_VERIFY …";
  - o botão **Corrigir opções**;
  - o chip "N bloqueadas · Xs".
- Botão **Diagnóstico** por servidor, com as abas Consultas pesadas, Bloqueios e Deadlocks. Cada aba tem Atualizar.

### 25.5 Testes

| Camada | Testes |
| --- | --- |
| Domínio | avisos das opções; nome e collation do banco novo; bloqueio vira valor da regra |
| Agente (SQL real, Testcontainers) | AUTO_CLOSE detectado e corrigido; bloqueio real entre duas conexões aparece no monitor e na cadeia; consulta pesada aparece no top; deadlock forçado entre duas transações aparece no `system_health`; banco novo criado com as opções certas; nome inválido recusado sem tocar no SQL |
| Aplicação/API | permissões `databases.diagnose`/`databases.manage`; auditoria; alertas de AUTO_CLOSE e bloqueio |
| Web | chips, corrigir, novo banco, diálogo de diagnóstico |
| Laboratório | `deploy/lab/sql_e2e.py`: banco novo pelo BIM, AUTO_CLOSE do LabDb (Express) corrigido, bloqueio de 40 s gera alerta, deadlock aparece no diagnóstico |

### 25.6 Resultados (2026-12-10)

- Testes: Unit 488, Agent 66, Agent.SqlServer 112 (10 novos contra SQL Server Express real), Api 118 e web 189, todos verdes.
- Achados durante o TDD:
  - o texto da sessão bloqueada vinha na forma parametrizada pelo SQL Server (`(@1 int,@2 tinyint)UPDATE ...`);
  - a cadeia passou a usar `sys.dm_exec_input_buffer`, que mostra o lote que o programa enviou;
  - os deadlocks são lidos do ring buffer do `system_health`, porque o arquivo `.xel` pode demorar a receber o evento.
- Laboratório (`deploy/lab/sql_e2e.py`, nuvem):

| Cenário | Medido |
| --- | --- |
| Banco novo pelo BIM | agente criou em 4 s (FULL, AUTO_CLOSE OFF, CHECKSUM); no inventário em 19 s |
| AUTO_CLOSE ligado no SQL | aviso e alerta em 35 s; "Corrigir opções" desligou e o alerta fechou em 30 s |
| Bloqueio de 100 s | inventário mostrou a sessão bloqueada; cadeia com a raiz no diagnóstico (8 s); alerta aos 41 s de espera; fechou depois do ROLLBACK |
| Consulta pesada | 1ª no top por CPU, diagnóstico em 4 s |
| Deadlock forçado | apareceu com a vítima e os dois processos, diagnóstico em 4 s |

## 26. Sprint 16 — Ensaio de failover, retenção dos health checks e checkpoint assinado da auditoria (RF113, R2)

### 26.1 Problema

- **RF113.** O único jeito de ensaiar um failover hoje é o laboratório (`deploy/lab`). Em produção, o operador só
  descobre que algo impede a troca (pasta de entrega, testemunha, réplica atrasada) na hora do problema.
- **Retenção.** Os resultados brutos dos health checks ficam 7 dias, fixo no código (§17.1). A disponibilidade de
  30 dias (RF124) usa só os períodos de indisponibilidade, mas quem quer ver o histórico bruto além de 7 dias não pode.
- **R2.** A cadeia de hash da auditoria (RNF012) detecta a alteração de um registro. Ela não detecta quem tem acesso
  de escrita ao Postgres e reescreve a cadeia inteira, recalculando os hashes. Além disso, `GET /audit` verifica a
  cadeia toda a cada consulta.

### 26.2 Decisões

| # | Decisão |
| --- | --- |
| D32 | **Ensaio guiado** (`POST /failovers/rehearsals`, `failover.request`): não muda nada, nem manda comando para agente. Roda as mesmas verificações do pedido real e monta, etapa por etapa, o que a execução faria, com `Ok`, `Atenção` ou `Bloqueia` e a explicação em português. É auditado (`failover.rehearsal`) e guardado para o histórico de ensaios. |
| D33 | No ensaio de failover não planejado com o primário no ar, a falta de quórum e de isolamento é o esperado. Essas etapas aparecem como `Atenção`, com o que vai acontecer numa queda de verdade, e não bloqueiam o ensaio. |
| D34 | **RTO estimado**: a mediana do RTO observado nos últimos 5 failovers/trocas do grupo que deram certo. Sem histórico, 60 s, marcado como "sem histórico". A **perda estimada** é a do validador (US004). |
| D35 | **Retenção dos health checks** configurável em `Retention:HealthCheckDays` (padrão 7, de 1 a 90). A tela Aplicações mostra a retenção em uso. Os períodos de indisponibilidade continuam guardados. |
| D36 | **Checkpoint assinado**: de hora em hora (`Audit:CheckpointIntervalMinutes`, padrão 60), se a cadeia cresceu, o BIM assina `sequência + hash + horário` do último registro com uma chave ECDSA P-256. A chave fica em arquivo fora do Postgres (`Audit:CheckpointKeyPath`; é gerada na primeira vez, com permissão 600). Cada checkpoint também é gravado num arquivo JSONL, só de acréscimo, ao lado da chave (`checkpoints.jsonl`). Assim, apagar ou trocar checkpoints no banco aparece na verificação. |
| D37 | **Verificação** (`GET /audit/verify`, `audit.read`): cadeia completa, assinatura de cada checkpoint, hash do registro na sequência do checkpoint e comparação com o arquivo. Ela devolve o primeiro problema encontrado. `GET /audit` passa a verificar só do último checkpoint válido em diante. `GET /audit/checkpoints` exporta os checkpoints com a chave pública (PEM), para guardar fora do BIM. |

### 26.3 Ensaio: etapas e regras

| Etapa (igual à execução) | Bloqueia quando | Atenção quando |
| --- | --- | --- |
| Validar condições | alvo não secundário, réplica não íntegra, agente do alvo fora, grupo ocupado; na troca planejada, o primário fora | — |
| Isolar o primário | troca planejada sem pasta de entrega no alvo (o antigo primário vira réplica por ela) | failover: quórum e isolamento seriam exigidos (D33) |
| Aplicar logs restantes | — | a perda estimada passa de 5 min |
| Promover a réplica | — | — |
| Atualizar o roteamento | — | o grupo não tem endpoint de escrita publicado |
| Validar a aplicação | — | o alvo não tem endpoint SQL configurado |
| Registrar o resultado | — | — |

O ensaio fica `Pronto` quando nenhuma etapa bloqueia.

### 26.4 Contratos

- Ensaio:
  - `POST /failovers/rehearsals {groupId, targetServerId, planned}` → `RehearsalDto`, com `ready`, `steps[]`, `estimatedRtoSeconds`, `rtoBasis`, `estimatedLossSeconds`, `blockers[]`, `quorum` e `at`.
  - `GET /failovers/rehearsals?groupId=` lista os últimos 20.
- Auditoria:
  - `GET /audit/verify` → `{chainValid, entries, checkpoints, checkpointsValid, lastCheckpoint, keyId, problem}`.
  - `GET /audit/checkpoints` → `{publicKeyPem, keyId, items[]}`.
- Aplicações: `GET /applications/settings` → `{healthCheckRetentionDays}`.

### 26.5 Testes (TDD)

| Camada | Testes |
| --- | --- |
| Domínio | ensaio pronto; cada bloqueio vira a etapa certa; D33 com o primário no ar; RTO pela mediana e sem histórico; checkpoint: payload estável, assinatura válida, registro adulterado, cadeia reescrita sem a chave, checkpoint apagado (arquivo × banco) |
| Aplicação | ensaio não cria operação nem comando e audita; checkpoint só quando a cadeia cresce; retenção configurável na limpeza e na leitura |
| API | permissões; ensaio de grupo inexistente; verificação ok e depois de adulterar um registro direto no banco |
| Web | tela de ensaio (etapas e estimativas); verificação da auditoria; retenção na tela Aplicações |
| Laboratório | `deploy/lab/rehearsal_e2e.py`: ensaio pronto com a réplica saudável; com o agent02 parado, o ensaio bloqueia e nada muda no grupo; checkpoint criado e verificação ok |

### 26.6 Resultados (2026-12-10)

- Testes: Unit 496, Agent 60, Api 119 e web 181, todos verdes.
- Laboratório (`deploy/lab/rehearsal_e2e.py`, nuvem): todos os cenários passaram.
  - Com a réplica saudável, o ensaio de troca planejada ficou pronto, com as 7 etapas. Geração, primário e operações não mudaram.
  - Com o agent02 parado, o ensaio passou a bloquear em 30 s ("o agente do alvo está fora do ar"). Ficou pronto de novo 10 s depois de o agente voltar.
  - O ensaio de failover com o primário no ar ficou pronto, com "Atenção" no isolamento (D33).
  - O checkpoint foi assinado e a verificação conferiu 40 registros e 2 checkpoints (um do trabalho de fundo ao subir, outro pedido). O arquivo `checkpoints.jsonl` está no volume de chaves e a chave tem permissão 600.
- Achado no laboratório: o grupo continua "saudável" por alguns segundos depois de o agente da réplica parar, porque vale o último relatório. O ensaio usa o heartbeat do agente, então bloqueia antes da tela de Sincronização mudar.

## 27. Sprint 17 — Alertas por WhatsApp pela Evolution API (RF129)

### 27.1 Problema

D13 deixou o WhatsApp fora do sprint 7, porque a API oficial exige conta Business e modelos aprovados. O Alcimar já
usa a Evolution API (gateway de WhatsApp que ele mesmo hospeda) e escolheu esse caminho em 2026-12-10.

### 27.2 Decisões

| # | Decisão |
| --- | --- |
| D38 | Novo tipo de canal `WhatsApp`, enviado pela Evolution API v2: `POST {baseUrl}/message/sendText/{instance}`, cabeçalho `apikey` e corpo `{number, text}`. Fecha D13. |
| D39 | Campos do canal: `baseUrl` e `instance` (obrigatórios) e `to` (um ou mais destinos separados por vírgula). Cada destino é um número só com dígitos, de 10 a 15, com DDI (ex.: 5511999998888), ou um grupo (`...@g.us`). A chave (`apikey`) é o segredo do canal, guardada cifrada como o token do Telegram. |
| D40 | `baseUrl` em HTTPS. HTTP só para endereço interno: `localhost`, IP privado ou nome sem ponto (serviço do Docker). Assim a chave não atravessa a internet em texto puro. A saída passa pela proteção contra SSRF (D17), como o webhook. |
| D41 | Texto: título em negrito do WhatsApp (`*...*`), linha em branco e o corpo. Um envio por destino; se algum falhar, a entrega é tentada de novo pela caixa de saída (D14) e o erro nunca mostra a chave. |

### 27.3 Testes (TDD)

| Camada | Testes |
| --- | --- |
| Domínio | campos obrigatórios; números e grupos válidos e inválidos; HTTP só para endereço interno; chave obrigatória |
| Infraestrutura | envio real para um servidor HTTP local: caminho, `apikey`, `number` e `text` de cada destino; erro sem vazar a chave |
| Aplicação/API | canal salvo e testado pelo botão Testar; WhatsApp entra na lista de canais |
| Web | formulário do canal WhatsApp (URL, instância, destinos e chave) |
| Laboratório | `deploy/lab/whatsapp_e2e.py`: o serviço `hooks` faz o papel da Evolution API e confere a `apikey` |

### 27.4 Resultados (2026-12-10)

- Testes: unidade, API (inclui envio real para servidor HTTP local) e web passam.
- Laboratório (`whatsapp_e2e.py`, na nuvem): chave errada recusada com HTTP 401 sem mostrar a chave; com a chave certa o
  teste chega aos 2 destinos (número e grupo) pela instância `bonomi alertas`; parando o SQL-01 o incidente abre e o
  WhatsApp "Alerta" chega 60 s depois; religando, o "Resolvido" chega em 10 s.
- Achado: o `JsonContent.Create` do .NET manda o corpo em partes (*chunked*, sem `Content-Length`), e o servidor do
  laboratório leu corpo vazio. O envio passou a usar corpo bufferizado, com teste que confere o `Content-Length`.
  Isso também evita problema com proxies na frente da Evolution API.

## 28. Sprint 18 — Monitoramento do Acronis Cyber Protect Cloud (RF071, cópia externa)

Escolhido pelo responsável em 10/12/2026: a cópia externa continua no Acronis, que ele já usa, e o BIM passa a
**vigiar** se ela está acontecendo. O módulo S3 próprio (RF071 original) fica fora. Edição confirmada: Acronis Cyber
Protect Cloud (serviço na nuvem, com API pública).

### 28.1 Problema

Hoje a falha de um backup externo só aparece no console do Acronis ou num e-mail dele. O BIM já sabe tudo dos backups
locais (cadeia, verificação, teste de restauração), mas não sabe se a cópia fora do servidor está em dia. Queremos o
estado do Acronis ao lado do resto, com os mesmos alertas, incidentes e canais (e-mail, Telegram, webhook, WhatsApp).

### 28.2 API usada (somente leitura)

| Passo | Chamada |
| --- | --- |
| Token | `POST {datacenter}/api/2/idp/token`, `grant_type=client_credentials`, Basic com client id e secret. Resposta `access_token`, `expires_on` (Unix). |
| Token do cliente (opcional) | Se o cliente de API for do parceiro: `POST {datacenter}/bc/idp/token`, `grant_type=urn:ietf:params:oauth:grant-type:jwt-bearer`, `assertion` = token base, `scope=urn:acronis.com:tenant-id:{tenant}`. |
| Estado da proteção | `GET {datacenter}/api/resource_management/v4/resource_statuses?type=resource.machine&limit=100`, paginado por `after` (cursor em `paging.cursors.after`). Cada item traz `context` (`id`, `name`, `user_defined_name`), `aggregate.status` e `policies[]` (`type`, `last_run`, `last_success_run`, `next_run`). |

O token é guardado em memória até 60 s antes de vencer. Nada é escrito no Acronis.

### 28.3 Decisões

| # | Decisão |
| --- | --- |
| D42 | O BIM **monitora** o Acronis; não agenda, não dispara e não restaura backups dele. Só leitura, com um cliente de API criado pelo responsável no console do Acronis. |
| D43 | Integração única por instalação: URL do datacenter (ex.: `https://br01-cloud.acronis.com`), client id, client secret (cifrado como os segredos dos canais) e, opcional, o tenant do cliente. URL em HTTPS; HTTP só para endereço interno (mesma regra do D40, para o laboratório). Saída pela proteção contra SSRF (D17). |
| D44 | Sincronização a cada 10 min (`Acronis:SyncMinutes`, 5 a 60) e pelo botão "Sincronizar agora". Cada máquina vira um registro `AcronisWorkload` (estado, planos, última execução, último sucesso, próxima execução). Máquina que some do Acronis é marcada como removida e não alerta. |
| D45 | A máquina do Acronis é ligada ao servidor do BIM pelo nome (sem diferenciar maiúsculas, comparando o nome curto, antes do primeiro ponto). Ligada, o alerta entra no incidente do servidor; sem ligação, vira um recurso próprio `acronis/{id}`. |
| D46 | Duas regras novas, editáveis na tela Alertas: `acronis.backup.age` (horas desde o último backup com sucesso; alerta 26 h, crítico 50 h) e `acronis.status` (0 = ok, 1 = aviso, 2 = erro/crítico do Acronis; alerta 1, crítico 2). Máquina sem plano de backup não alerta (aparece como "sem plano"). |
| D47 | Falha da própria integração (credencial errada, Acronis fora do ar) não vira alerta por máquina: a tela mostra o último erro, e a regra `acronis.sync` (minutos sem sincronizar; alerta 60, crítico 180) avisa quando os dados envelhecem. |

### 28.4 Telas e permissões

- Nova página **Backup externo**: cartão da integração (estado, última sincronização, erro), lista de máquinas com
  estado, planos, último sucesso ("há 5 h"), próxima execução e servidor do BIM ligado. Botões "Configurar",
  "Testar conexão" e "Sincronizar agora".
- Ver a página: `servers.read`. Configurar/sincronizar: `alerts.manage` (mesmo nível dos canais de notificação).
  Toda mudança de configuração é auditada, sem o segredo.

### 28.5 Testes (TDD)

| Camada | Testes |
| --- | --- |
| Domínio | validação da URL, client id e tenant; avaliação de uma máquina (idade do último sucesso só dos planos `policy.backup.*`, estado do Acronis em nível, sem plano); ligação pelo nome curto |
| Infraestrutura | cliente HTTP contra servidor local: token Basic, token do cliente quando há tenant, paginação pelo cursor, cache do token, erro sem vazar o segredo |
| Aplicação/API | salvar/ler sem devolver o segredo, testar conexão, sincronizar (cria, atualiza, marca removida), alertas abrem incidente no servidor ligado e encerram quando volta |
| Web | página Backup externo: lista, idade, formulário de configuração |
| Laboratório | `deploy/lab/acronis_e2e.py`: o serviço `hooks` faz o papel do Acronis; máquina SQL-01 ligada ao servidor; backup "falha" e "envelhece" → incidente e aviso; volta ao normal → encerra |

### 28.6 Riscos

- O formato exato da paginação e dos estados pode variar entre versões da API do Acronis: o cliente aceita campos
  ausentes, para em 50 páginas e registra o que não entendeu. Validar com a conta real do responsável antes de confiar
  nos alertas (homologação H12).
- Clientes de API criados no nível do parceiro precisam do tenant do cliente (segundo passo do token).

### 28.7 Resultados (2026-12-10)

- Testes: unidade 499, API 120 (inclui o cliente contra um servidor local que imita o Acronis: token Basic, token do
  cliente, paginação e cache do token) e web 183 passam.
- Laboratório (`acronis_e2e.py`, na nuvem; o `hooks` imita o Acronis com páginas de 2 máquinas): secret errado recusado
  com 401 sem vazar o secret; 3 máquinas sincronizadas em 2 páginas, `sql-01.lab.local` e `sql-02.lab.local` ligadas a
  SQL-01 e SQL-02; backup do SQL-01 "falha" há 60 h: incidente crítico no SQL-01 em 15 s, com webhook `opened`; backup
  volta: alertas normalizam e o incidente encerra sozinho em 15 s, com webhook `resolved`.
- Achado: como o incidente agrupa tudo do servidor (RF132), um alerta novo que entra num incidente já crítico não gera
  aviso novo (só abertura, agravamento e resolução avisam). No laboratório o disco do host passa de 75 % e mantinha o
  incidente do SQL-01 aberto; o roteiro desliga a regra de disco durante o teste. Avisar também quando um alerta novo
  entra no incidente fica como melhoria.
- Pendente: homologação H12 com a conta real do Acronis (formato da paginação e dos estados, §28.6).

## 29. Sprint 19 — Pacote de instalação para servidores reais

Escolhido pelo responsável em 10/12/2026, antes de instalar o BIM fora do laboratório. Hoje a instalação do agente
pede `dotnet publish` em cada servidor e edição de JSON à mão, e o compose do BIM-01 publica a API em HTTP na 8080.

### 29.1 Objetivo

- Instalar um agente em cerca de 2 minutos com **um comando** copiado da tela Servidores, em Windows ou Linux.
- BIM-01 com **HTTPS automático** e só as portas 80/443 abertas ao público (8443 continua só na rede privada, R3 do pentest).
- Agente e BIM sempre na mesma versão: o próprio BIM serve os pacotes do agente.

### 29.2 Decisões

| # | Decisão |
| --- | --- |
| D48 | Os pacotes do agente são gerados **dentro da imagem da API** (`dotnet publish` autocontido, arquivo único, para `win-x64`, `linux-x64` e `linux-arm64`) e servidos pelo BIM em `/agent/`. O repositório é privado, então baixar do GitHub exigiria credencial em cada servidor; servir do BIM também garante agente e BIM na mesma versão. |
| D49 | Rotas anônimas e somente leitura: `GET /agent/install.sh`, `GET /agent/install.ps1`, `GET /agent/packages` (nome, tamanho e SHA-256) e `GET /agent/packages/{arquivo}`. Só arquivos da pasta de pacotes, sem subpastas; nenhum segredo neles. O que autoriza o agente continua sendo o token de uso único. |
| D50 | Instaladores `install.sh` (systemd) e `install.ps1` (serviço do Windows): baixam o pacote do BIM, **conferem o SHA-256**, instalam em `/opt/bonomi-agent` ou `C:\Program Files\Bonomi\Agent`, gravam a configuração e criam e iniciam o serviço. Reexecutar atualiza o binário e mantém a configuração e a identidade do agente. Modo `--dry-run` / `-DryRun` mostra o que faria. |
| D51 | Configuração do agente fora da pasta do programa, para a atualização não apagar: `/etc/bonomi-agent/agent.json` (0600, root) e `C:\ProgramData\Bonomi\Agent\agent.json` (só Administradores e SYSTEM). O agente lê esse arquivo além do `appsettings.json` (variável `BIM_AGENT_CONFIG` troca o caminho). Connection string do SQL e token ficam só ali. |
| D52 | No Linux o serviço roda como root com proteções do systemd (`NoNewPrivileges`, `ProtectSystem=full`, `PrivateTmp`, `ProtectHome`): ele precisa ler as pastas de backup do SQL Server e o socket do Docker. No Windows roda como LocalSystem. |
| D53 | HTTPS do painel: a API (8080) deixa de ser publicada e o nginx do painel fica só em `127.0.0.1:8081`. Na frente dele, ou o nginx que já existe na VPS (Cloudflare Origin Certificate), ou o **Caddy** do compose (perfil `https`) com `BIM_TLS` = e-mail (Let's Encrypt), caminhos do certificado de origem do Cloudflare, ou `internal`. O Caddy entrega um único `X-Forwarded-For` com o IP do operador (`CF-Connecting-IP` só de proxies confiáveis, `BIM_TRUSTED_PROXIES` = blocos do Cloudflare); o nginx aceita esse cabeçalho só da rede do compose (`real_ip`) e repassa `X-Forwarded-Proto`. HSTS ligado por padrão. A 8443 nunca passa pelo Cloudflare: só no IP do WireGuard. Sem o perfil `https`, `BIM_DOMAIN`/`BIM_TLS` não são exigidos (padrão `localhost`/`internal`), para quem usa o nginx da VPS (achado da instalação real, teste `deploy/agent/tests/test_compose.py`). |
| D54 | A tela Servidores, depois do cadastro, mostra o comando pronto para Linux e para Windows com a URL do BIM, a URL do canal dos agentes (`AgentGateway:PublicUrl`, ex.: `https://10.8.0.10:8443`), o `ServerId` e o token. |

### 29.3 Testes (TDD)

| Camada | Testes |
| --- | --- |
| Agente | lê `agent.json` do caminho padrão ou de `BIM_AGENT_CONFIG`; sem o arquivo continua com o `appsettings.json` |
| API | lista de pacotes com SHA-256; download; nome com `..`, `/` ou desconhecido = 404; scripts servidos como texto; URL do canal dos agentes na resposta do cadastro |
| Instaladores | `install.sh` num root falso (`--root`) e `install.ps1` com `pwsh -Root`: pacote conferido, binário, `agent.json` (0600 no Linux), unit do systemd; hash errado aborta; reexecução mantém a configuração; `install.ps1` só em ASCII (Windows PowerShell 5.1 lê sem BOM como ANSI). No CI, instalação de verdade com systemd (Ubuntu) e como serviço (Windows), seguida de desinstalação |
| Web | comandos de instalação montados com aspas certas para bash e PowerShell |
| Laboratório | servidor novo cadastrado pela API; um container Debian limpo baixa o instalador do BIM, instala e o agente fica Online |

### 29.4 Resultados

| Verificação | Resultado |
| --- | --- |
| Agente (`AgentConfigurationTests`, `AgentConfigWriterTests`) | 92 testes do agente passando |
| API (`AgentPackagesApiTests`, rotas anônimas no `SecurityTests`) | 138 testes da API passando |
| Instaladores (`deploy/agent/tests`, `pwsh` no Linux) | 14 testes passando (install.sh 7, install.ps1 7) |
| Web (`agentInstall.test.ts`, tela Servidores) | 221 testes passando |
| Laboratório (`install_e2e.py`) | pacotes de 45–48 MB com SHA-256; Debian limpo instalou pelo `curl … \| sh`, `agent.json` 0600, Online em 3 s; reexecução manteve a configuração |
| Caddyfile / nginx.conf | `caddy validate` e `nginx -t` sem erros |
| CI | instalação real como serviço systemd (Ubuntu) e serviço Windows pelo Windows PowerShell 5.1, seguida de desinstalação |

## 30. Sprint 20 — Ajustes da instalação real (SRV-1 com 22 bancos e Acronis)

### 30.1 Objetivo

A primeira instalação em produção (SRV-1: SQL Server 2017 Standard com 22 bancos, de 4 MB a 297 GB, e Acronis fazendo 3
backups completos por dia) mostrou três comportamentos perigosos ou que travam o agente:

1. Sem `Agent:SqlServer:Databases`, o agente fazia backup automático de **todos** os bancos do servidor (inclusive os de
   centenas de GB, num disco já em 75%) e backup de log a cada 30 s de todos os bancos em FULL.
2. A base da cadeia era o último backup completo do `msdb`, de qualquer ferramenta. Com o completo do Acronis, o agente ia
   direto para os backups de log, sobre uma base que o BIM não tem como restaurar.
3. `xp_create_subdir` só roda para `sysadmin`, mesmo com `GRANT EXECUTE`. O login de privilégio mínimo do roteiro (§29,
   HOMOLOGACAO §3.1) nunca conseguia gravar um backup.

### 30.2 Decisões

| # | Decisão |
|---|---|
| D55 | Backup automático é **opt-in por banco**, escolhido **no painel**: chave "Backup automático pelo BIM" na política do banco (`AutomaticEnabled`, desligada por padrão, levada ao agente na política, campo 14 do gRPC). Como alternativa local, `Agent:SqlServer:Databases` (instalador `-Databases` / `--database`; `*` = todos). Sem nenhum dos dois o banco só é monitorado. Monitoramento, backup manual pelo painel e restaurações continuam valendo para todos. Banco de grupo de sincronização precisa estar na lista dos dois servidores (vale após um failover). |
| D56 | A base da cadeia do BIM é o último backup completo **gravado na pasta de backup do agente** (`BackupDirectory`). Completos de outras ferramentas (Acronis, planos de manutenção) não contam: sem completo próprio, o primeiro backup automático é um completo. Completos externos não quebram a cadeia de log; quem trunca o log (ex.: "Truncate logs" do Acronis) quebra, e isso fica no roteiro. |
| D57 | A pasta do banco dentro de `BackupDirectory` é criada pelo `xp_create_subdir` e, se o SQL negar (erro 229 ou "must be a member of sysadmin"), pelo próprio agente (`Directory.CreateDirectory`, herdando a permissão da pasta-mãe). Com isso o login do agente não precisa de `sysadmin`. No Linux (laboratório) segue o `xp_create_subdir`, que cria a pasta como `mssql`. |
| D59 | Instalação simplificada (pedido do usuário depois do SRV-1): na tela Servidores, "Servidor com SQL Server" acrescenta `-SqlServer` ao comando. O instalador detecta a instância, usa a autenticação integrada do serviço, cria `C:\BIM\Backups` e `C:\BIM\Inbox` com escrita para `NT SERVICE\MSSQL...`, liga o envio direto na 8444 só para a /24 do canal dos agentes e aplica as permissões do agente no SQL com o usuário de quem roda o instalador (`sql-setup.sql`, sem sysadmin; `db_backupoperator` em todos os bancos de usuário e no `model`). Se o administrador do Windows não for administrador do SQL, avisa e deixa o script para o SSMS. A tela Bancos mostra só os bancos gerenciados (backup automático ligado, completo do BIM ou réplica), com "Mostrar outros bancos do servidor". Próxima rodada: assistente gráfico do Windows com ícone de status, usando a mesma configuração. |
| D58 | No Windows o login recomendado é a autenticação integrada do serviço (`NT AUTHORITY\SYSTEM`, sem senha gravada), com os mesmos papéis mínimos; o `bim_agent` com senha continua como alternativa e exige o modo misto. |

### 30.3 Testes (TDD)

| Teste | Garante |
|---|---|
| `SqlServerAgentLoopTests`: sem lista, nenhum backup automático; com lista, só os listados (sem diferenciar maiúsculas); `*` = todos | D55 |
| `BackupSqlTests` (SQL Server real): completo feito fora da pasta do agente não conta como base; com completo próprio, conta | D56 |
| `BackupFolderTests`: permissão negada no `xp_create_subdir` cai para a criação local; outro erro do SQL é repassado | D57 |
| `test_install_ps1.py` / `test_install_sh.py`: `-Databases` / `--database` gravam `Agent:SqlServer:Databases:N` | D55 |
| `BackupPolicyTests` / `BackupPolicySourceTests`: chave do painel desligada por padrão, chega ao agente, sobrevive a reinício com o BIM fora e liga o backup só daquele banco | D55 |
| `test_install_ps1.py`: `-SqlServer` grava conexão integrada, pastas, 8444 e o `sql-setup.sql` (sem sysadmin); instância nomeada e valores explícitos | D59 |
| Web: `isManaged`, tela Bancos oculta os não gerenciados, chave na política, `-SqlServer` no comando | D55, D59 |
| Laboratório: `LabDb` na lista dos dois agentes; E2Es de backup e sincronização continuam passando | D55 |

Fora deste sprint (próximo): alerta no painel quando o agente não consegue entrar no SQL Server (hoje só aparece no log do
Windows, como o erro 18456 do SRV-1).

## 31. Sprint 21 — Erro de e-mail legível

Na produção, o teste do canal de e-mail com Gmail/Google Workspace só mostrava "The SMTP server has unexpectedly
disconnected.", sem dizer em que etapa nem o que o servidor respondeu. A rede da VPS até `smtp.gmail.com:587` estava
OK (STARTTLS completo de dentro do container da API) e credencial inventada recebe `535` normalmente.

- **D60.** O `SmtpSender` grava a conversa SMTP em memória (`ProtocolLogger` com `RedactSecrets`) e, em caso de falha,
  lança `SmtpDeliveryException` com a etapa (conexão, autenticação ou envio), o servidor e a porta, a mensagem original
  e a última resposta do servidor. Desconexão durante a autenticação ganha a dica de login bloqueado/senha de app do
  Google. A senha nunca aparece (é trocada por `***` se vier em alguma mensagem). O texto vai para o "Último erro" do
  canal e para as entregas, como antes.

| Teste (SmtpSenderTests, servidor SMTP falso) | Decisão |
| --- | --- |
| Desconexão no AUTH: etapa, servidor, dica, sem senha | D60 |
| Resposta 454 antes de fechar aparece no erro | D60 |
| 535 mostra código e texto | D60 |
| Porta fechada: etapa conexão | D60 |

## 32. Sprint 22 — Várias contas do Acronis

O BIM monitorava uma única conta (integração singleton, SDD §28). O cliente tem mais de um Acronis Cyber Protect Cloud
(outro login, tenant ou datacenter) e quer ver todos na tela **Backup externo**.

- **D61.** `AcronisIntegration` vira uma lista de **contas**, cada uma com `Name` (1 a 80 caracteres, único sem
  diferenciar maiúsculas), URL, client id, tenant opcional, segredo cifrado e estado de sincronização próprios. A conta
  que já existia mantém o id `...ac01` e recebe o nome "Acronis" na migração.
- **D62.** `AcronisWorkload` ganha `IntegrationId`. O id externo é único **por conta** (índice `IntegrationId+ExternalId`);
  a sincronização de uma conta só marca como removidas as máquinas dela. Apagar uma conta apaga as máquinas dela.
- **D63.** API: `GET/POST /integrations/acronis/accounts`, `PUT/DELETE /integrations/acronis/accounts/{id}`,
  `POST .../{id}/test` e `.../{id}/sync`. As rotas antigas (`/integrations/acronis`, `/test`, `/sync`) continuam e
  agem sobre a conta `...ac01`. `GET /workloads` traz a conta de cada máquina. Criar, alterar e apagar são auditados
  (`acronis.account.create|update|delete`), nunca com o segredo.
- **D64.** Sincronização automática por conta, cada uma no seu intervalo. Alertas: `acronis.sync` por conta (alvo
  `integration/acronis` para a conta original, `integration/acronis/{id}` para as outras); as mensagens das máquinas
  citam o nome da conta quando há mais de uma.

| Teste | Decisão |
| --- | --- |
| Domínio: nome obrigatório e limitado; conta nova tem id próprio | D61 |
| Serviço: duas contas sincronizam separadas; mesma id externa em contas diferentes não se mistura; remoção só na conta | D62 |
| Serviço: nome repetido recusado; apagar conta apaga máquinas; auditoria sem segredo | D61, D62, D63 |
| Serviço: sincronização automática vence por conta; alertas por conta com o nome | D64 |
| API: CRUD de contas com permissões, rotas antigas seguem funcionando | D63 |
| Web: lista de contas, "Adicionar conta", coluna Conta na tabela de máquinas | D61, D63 |

## 33. Sprint 23 — Alertas que não podem sumir num incidente aberto

Produção, 11/12: o agente do SRV-1 parou às 01:59 UTC e ninguém foi avisado por 7 h. O alerta `agent.silence`
disparou (Crítico), mas entrou no incidente nº 3 do SRV-1, aberto desde a instalação com 21 alertas `backup.failure`
de bancos que o BIM nem protege. O incidente já era Crítico: sem abertura nem agravamento, nenhuma notificação saiu.

- **D65.** `Incident.ObserveChange` devolve `None`, `Escalated` ou `NewCriticalAlert`. Um alerta que fica **Crítico**
  (novo, ou voltando de Normal/Aviso) num incidente que já era Crítico é notícia: vai aos canais como evento
  `NewAlert`, com o alerta no assunto ("[BIM] Novo alerta crítico em SRV-1: Agente sem comunicação…"). Aviso novo num
  incidente crítico continua sem notificar, para não virar ruído. `Observe` (bool de agravamento) segue igual.
- **D66.** `backup.failure` só vale para banco que o BIM protege: com a chave "Backup automático pelo BIM" ligada
  na política, ou com algum backup verificado entre os 20 mais recentes (lista local do agente, D55). Para os outros
  a leitura é 0 ("BIM não faz backup de X"), o alerta volta a Normal e o incidente fecha sozinho.

| Teste | Decisão |
| --- | --- |
| Incidente: crítico novo num incidente crítico é `NewCriticalAlert`; repetido não; volta e cai de novo sim; aviso não | D65 |
| Serviço: agente calado dentro de incidente crítico de CPU notifica cada canal uma vez, com o alerta no assunto | D65 |
| Serviço: falhas de banco não protegido não abrem nem seguram incidente | D66 |
| Serviço: banco com a chave ligada, ou com backup verificado antes, continua alertando | D66 |
- **D67.** No mesmo dia, o log do SRV-1 mostrou o heartbeat quebrando a cada ciclo com "The operation has timed out.
  (docker:80)": o Docker Desktop do Windows Server para quando a sessão do usuário fecha e o pipe não responde. O
  `AgentCycle` passa a chamar o inventário com tempo limite (45 s, com `WaitAsync`, que abandona a chamada mesmo se o
  pipe ignorar o cancelamento) e, se falhar, registra um aviso uma vez e só tenta de novo depois de 5 min. Heartbeat,
  comandos, SQL e backups seguem normalmente. Quando o Docker volta, o log avisa e o inventário é retomado.

| Teste (agente) | Decisão |
| --- | --- |
| Docker que nunca responde não segura o ciclo | D67 |
| Erro do Docker vai ao log uma vez e só é tentado de novo depois da pausa | D67 |

## 34. Envio direto sem reconferir e limpeza do secundário (sprint 24)

**Problema (produção, 11/12/2026).** O grupo FiadoDigital mostrava atraso de réplica estável de 2 min com 0 arquivos pendentes, embora o SRV-1 gere um log a cada 30 s. `ListShippableAsync` devolve todos os backups desde o penúltimo full (mais de mil arquivos) e o `GrpcPeerShipper` fazia uma chamada `Has` para cada um, a cada ciclo, pelo túnel WireGuard. Cada log novo só era enviado depois dessa fila de perguntas.

**D68.** O `GrpcPeerShipper` guarda em memória as chaves já confirmadas (`endpoint | thumbprint | grupo | geração | banco | arquivo | SHA-256`). Uma chave entra quando o secundário responde `Exists` ou quando o envio volta `Ok`. Arquivos confirmados não geram `Has`. A cada 10 min, e após qualquer falha de RPC, a memória é esvaziada e a lista inteira é conferida de novo, de modo que um secundário reconstruído recebe o que perdeu. Geração nova (failover) muda a chave e força nova conferência. `LastHasCalls` expõe quantas perguntas o último ciclo fez.

**Testes.** `Files_the_secondary_already_confirmed_are_not_asked_again_until_the_recheck` (mTLS real): 3 envios → 3 `Has`; log novo → 1 `Has`; ciclo sem novidade → 0; após 11 min → todos de novo; geração nova → todos de novo.

**D69. Limpeza da caixa de entrada do secundário.** Com o Acronis sem "truncar logs", nada apagava os arquivos recebidos no SRV-2. Depois de cada rodada saudável (não pausada, sem bloqueio e sem erro), o `RestoreWorker` apaga os arquivos cujo LSN final já foi restaurado e troca o manifesto `.json` por um marcador `.applied` com o mesmo conteúdo. O receptor direto (`Has`/`Receive`) e o envio por pasta tratam o marcador como "já entregue", então o primário não reenvia. Marcadores anteriores ao penúltimo completo conhecido também saem, porque o primário só confere a partir dele. Nomes terminados em `.applied` são recusados pelo receptor. Nada é apagado com a cadeia bloqueada ou o grupo pausado. No primário, os backups seguem a retenção da política (desligada por padrão; liga-se em Bancos → Política de backup).

**Testes D69** (`InboxCleanupTests`): rodada saudável deixa só o completo ainda não aplicado e os marcadores a partir do penúltimo completo; segunda rodada sem novidades continua sem erro; cadeia bloqueada e grupo pausado não apagam nada; envio por pasta não reenvia arquivo aplicado; receptor direto responde `Has` pelo marcador (SHA igual) e recusa nome `.applied`.

**Efeito esperado.** Atraso de réplica entre 30 e 60 s (intervalo do log + restauração) e caixa de entrada do secundário do tamanho de um ciclo entre completos.

## 35. Adicionar secundário a um grupo existente (sprint 25)

**Motivo (11/12/2026).** Terceira réplica do FiadoDigital no servidor Malta (SRV-4, outro provedor). Até aqui os secundários só eram definidos na criação do grupo; recriar o grupo refaria a réplica do SRV-2.

**D70.** `POST /api/v1/sync-groups/{id}/secondaries` (permissão `sync.manage`) com `SyncSecondaryRequest` (servidor, pasta ou endpoint do agente). O `SyncService.AddSecondaryAsync` aplica as mesmas conferências da criação (agente com mTLS, versão do SQL igual ou maior que a do primário, banco do grupo inexistente ou em RESTORING no novo servidor, banco não pertencer a outro grupo com esse servidor) e `ReplicationGroup.AddSecondary` recusa servidor que já é membro ou testemunha. A geração e os outros membros não mudam e nenhum backup extra é pedido: o primário passa a ter mais um destino e envia, desde o penúltimo completo, o que o novo secundário ainda não tem; o `RestoreWorker` dele começa pelo completo mais novo. Auditoria `sync.group.add-secondary`. Na tela Sincronização, botão "Adicionar secundário" com envio direto por padrão e endereço sugerido `IP do túnel:8444`.

**Testes.** Unidade: inclusão mantém o secundário atual, a geração e os comandos; o primário recebe os dois destinos; o novo recebe papel Secondary e o remetente fixado; regras de recusa (membro, primário, SQL mais antigo, banco ONLINE, sem pasta/endpoint, grupo inexistente). API: inclusão persistida e repetição recusada (400); DevOps sem `sync.manage` recebe 403. Web: diálogo esconde primário e secundários atuais, sugere `10.8.0.14:8444` e chama a API.

## 36. Reconferência gradual no envio direto (sprint 26)

**Problema (produção, 11/12/2026, após ab1855d).** Um incidente `sync.lag` do FiadoDigital abria a cada 10 min exatos (11:02, 11:12, … UTC), durava 2 a 3,5 min com atraso de 76 a 146 s e fechava sozinho, gerando 3 e-mails por ciclo. Causa: a reconferência do D68 esvaziava a memória a cada 10 min e o ciclo seguinte voltava a fazer um `Has` por arquivo (mais de mil, e crescendo) antes de enviar o log novo.

**D71.** A memória guarda o instante de cada confirmação. Em cada ciclo o `GrpcPeerShipper` confere e envia primeiro os arquivos que nunca foram confirmados (os novos), em ordem de término, e depois no máximo 20 confirmações vencidas (mais antigas que 10 min), das mais antigas para as mais novas. Falha de RPC não apaga mais a memória (isso também gerava uma varredura completa). Chaves de arquivos que saíram da lista do primário são descartadas. Um arquivo que sumiu do secundário volta quando a reconferência gradual chega nele.

**Testes.** `The_periodic_recheck_is_spread_over_cycles_and_never_delays_a_new_file`: após 11 min, o log novo vai junto de um lote de 2 reconferências; os ciclos seguintes completam o lote; arquivo apagado no secundário é reenviado na próxima volta. O teste do D68 segue valendo (sem reconferência dentro dos 10 min; geração nova confere tudo).

## 37. Envio em paralelo para cada secundário (sprint 27)

**Problema (produção, 11/12/2026).** Ao incluir o Malta (SRV-4) no grupo FiadoDigital, o primário começou a enviar o completo inicial (≈200 MB) para ele. O `SyncAgentLoop` enviava para um destino de cada vez e esperava terminar, então o SRV-2 ficou sem logs novos e o atraso dele subiu (100 s e crescendo) enquanto durou a transferência.

**D72.** Cada par banco→destino é enviado numa tarefa própria. O ciclo espera no máximo 20 s (`shipWait`) por todas; as que passarem disso continuam em segundo plano, e o destino é pulado nos ciclos seguintes até a tarefa terminar (nunca dois envios simultâneos para o mesmo destino). Erros por destino continuam registrados uma vez em `LastShipErrors`.

**Teste.** `A_slow_secondary_never_holds_the_others_back`: com um destino preso, o outro recebe em todos os ciclos e o preso não é repetido; liberado, volta a ser chamado no ciclo seguinte.

## 39. Modo operador único com MFA (sprint 29)

**Motivo (29/12/2026).** Na produção o BIM tem um só usuário. A regra de quatro olhos (RF103, §16.5) impede quem pediu de aprovar, então nenhuma troca planejada, failover ou reconstrução chegava a executar. Alcimar escolheu um modo opcional em que o próprio solicitante aprova, confirmando com o MFA.

**D78. Modo por grupo, desligado por padrão.** `PUT /api/v1/sync-groups/{id}/single-operator` com `{enabled, mfaCode}` (permissões `sync.manage` e `failover.approve`). Ligar exige um código MFA; desligar não. O grupo guarda quem ligou e quando, e `SyncGroupDto` publica os dois. Com o modo desligado, a regra de quatro olhos não muda.

**D79. Aprovar o próprio pedido exige um código MFA daquele momento.** `POST /failovers/{id}/approve` aceita `{mfaCode}` opcional, usado só quando quem aprova é quem pediu. Ter entrado com MFA não basta. O perfil continua tendo de ser `Approver` ou `SuperAdmin`, e a aprovação continua valendo 15 min para a geração em que foi dada. Outra pessoa aprova como antes, sem código.

**D80. Falha fechada.** Sem autenticador cadastrado, conta bloqueada, código errado ou código já usado numa confirmação: recusa com 403 e auditoria `Failed`. Código errado conta para o bloqueio da conta (5 erros, 15 min). O registro de códigos usados fica em memória, porque a API roda em uma instância; reiniciá-la o esvazia, e o código vence em poucos minutos. Se o modo for desligado entre aprovar e executar, a execução é recusada.

**Auditoria.** `failover.single-operator.enable`/`disable`, e `failover.approve` com `operador_unico=sim mfa=sim`. `FailoverDto.SelfApproved` marca a operação na tela.

**Limite aceito.** Neste modo não há conferência por uma segunda conta: o MFA prova quem é o operador, não que a decisão foi revisada.

**Testes.** Domínio: solicitante só aprova com a confirmação; perfil ainda exigido. Serviço: modo desligado, cada falha de MFA, execução recusada ao desligar, outra pessoa sem código. API: fluxo real com TOTP, código reutilizado, permissões. Web: diálogo do código, aviso quando o modo está desligado, ligar e desligar.

## 40. Usuários e "Meus dados" (sprint 29)

**Motivo (29/12/2026).** Só havia `GET` e `POST /users`, sem tela. O usuário também não conseguia mudar os próprios dados.

**D81. Usuários** (`users.manage`, hoje só SuperAdmin). `PUT /users/{id}` (nome e perfis), `POST /users/{id}/disable` e `/enable`, `/password` (nova senha) e `/mfa/reset` (perdeu o celular). Usuário não é excluído, só desativado, para a auditoria manter a quem apontar. Ninguém usa essas rotas na própria conta: assim sempre sobra um SuperAdmin ativo.

**D82. Meus dados** (qualquer usuário autenticado). `PUT /users/me` (nome); `POST /users/me/email` e `/users/me/password` (exigem a senha atual); `POST /users/me/mfa/reset` (exige a senha atual e um código do aplicativo ou de recuperação). Senha errada conta para o bloqueio da conta. O e-mail é o login e não há confirmação por mensagem.

**D83. Sessões encerradas na hora.** O token de acesso vale 30 min e não era reconferido. `BimUser.AccessVersion` vai no token; cada requisição autenticada compara a versão e se a conta está ativa, e responde 401 quando não bate. Mudar perfis, senha, e-mail ou MFA e desativar a conta aumentam a versão e trocam o carimbo de segurança, que invalida o token de renovação. Tokens anteriores a esta versão contam como versão 0.

**D84. A chave do MFA não sai por um token roubado.** `/auth/manage/2fa` do ASP.NET devolve a chave TOTP e permite trocá-la só com o token, o que anularia o §39. Com o MFA ativo essa rota responde 403; a troca passa por D82. `POST /auth/manage/info` (troca de senha sem auditoria) fica bloqueada.

**Telas.** Menu "Usuários" para quem tem `users.manage` e "Meus dados" para todos.

**Testes.** API: ciclo de vida, conta própria recusada, sessão antiga recusada, senha atual errada, chave TOTP protegida. Web: criar, editar, desativar, redefinir e cada formulário de "Meus dados".

## 41. Endereço SQL fixo para as aplicações (sprint 30, RF108)

**Motivo (29/12/2026).** O FiadoDigital roda no SRV-1 e no SRV-2, com balanceamento da Cloudflare, e os dois usam o SQL do SRV-1. Trocar o primário exigia mudar a string de conexão à mão nos dois servidores. Alcimar pediu que o BIM cuide disso.

**Visão.** A aplicação aponta para `127.0.0.1,14330` uma única vez. O agente do servidor escuta nessa porta e encaminha a conexão para o SQL do primário atual. Substitui o HAProxy previsto no §3.

```
site no SRV-1 → 127.0.0.1:14330 (agente) ┐
                                         ├→ endpoint SQL do primário da geração atual
site no SRV-2 → 127.0.0.1:14330 (agente) ┘
```

**D85. O agente encaminha TCP, sem ler o conteúdo.** Senha, criptografia e consultas passam intactas; o BIM nunca vê a string de conexão. Escuta só em `127.0.0.1`: nada novo fica exposto na rede. Limites: a autenticação do Windows (Kerberos) contra outro servidor não funciona por esse endereço, então a aplicação usa login SQL; aplicação em container não alcança o `127.0.0.1` do servidor.

**D86. O agente busca a rota; não recebe comando.** Uma chamada gRPC nova, `SyncSqlRoutes`, a cada 5 s: o agente informa o estado das suas rotas e recebe as vigentes. Difere do `UpdateSqlRouting` do §3 (comando) porque um servidor que estava fora do ar se corrige sozinho quando volta. Vale para qualquer servidor com agente, membro do grupo ou não. Rota com geração menor que a aplicada é ignorada.

**D87. O encaminhamento não depende do BIM.** A última rota fica em `sql-routes.json`, e o agente abre as portas a partir dela ao iniciar, antes de falar com o BIM. Com o BIM fora do ar, ou de versão antiga, a rota atual continua. A porta só fecha com resposta do BIM sem aquela rota.

| Falha | Efeito |
|---|---|
| BIM fora do ar | nenhum; a rota atual continua |
| Agente para ou é atualizado | as conexões daquele servidor caem até o serviço voltar; atualizar um servidor por vez |
| Só o SQL do primário cai | o site erra nos dois servidores até o failover; depois volta sem mexer na string |
| SRV-1 inteiro cai | o site do SRV-2 volta depois do failover; a Cloudflare precisa tirar o SRV-1 |
| Agente isolado do BIM durante a troca | continua no antigo primário, que está em RESTORING, READ_ONLY ou desligado (§16.3, §22.1): dá erro, não grava em dois lugares |

**D88. Troca de destino derruba as conexões antigas.** Destino novo: as conexões abertas daquela rota são fechadas, para o pool da aplicação descartá-las. Geração nova com o mesmo destino não derruba nada. Keepalive de 15 s + 3 × 5 s detecta um destino que sumiu sem avisar.

**D89. A troca só termina com a rota confirmada.** Com o endereço fixo ligado, `UpdateRouting` espera cada servidor de aplicação no ar informar porta aberta, geração e destino novos. Servidor fora do ar é pulado e citado no detalhe. Sem confirmação em 60 s, a etapa falha e a operação fica bloqueada para retomada; o banco já está promovido e a rota continua tentando.

**D90. Conferência antes da troca.** A cada 30 s o agente testa a conexão TCP com o SQL de todos os membros, não só do primário. A troca planejada é recusada (`RoutingNotReady`) se algum servidor de aplicação no ar não estiver encaminhando ou não alcançar o SQL do alvo. No failover por queda isso não bloqueia. Alvo sem endpoint SQL bloqueia os dois (`RoutingTargetWithoutEndpoint`). O teste cobre rede e firewall, não login nem permissão.

**D91. Configuração.** `PUT /sync-groups/{id}/sql-routing` com `{ port, serverIds }` (`sync.manage`); lista vazia desliga. Porta de 1024 a 65535, padrão 14330. Recusa: membro sem endpoint SQL, endpoint de membro em loopback ou com a mesma porta (faria um laço), servidor sem agente mTLS ativo, porta já usada por outro grupo no mesmo servidor. O grupo não pode ser excluído com o endereço fixo ligado, porque isso derrubaria o site.

**Logins SQL.** O login do site precisa existir em cada SQL que pode virar primário, com a mesma senha e o mesmo SID. O usuário do banco vai na réplica, mas o login fica no `master`, que não é replicado. `deploy/sql/copiar-login.sql` só lê: gera o `CREATE LOGIN` com o hash e o SID para rodar no outro servidor.

**Cloudflare.** O monitor precisa testar uma página que consulte o banco e responda 200 só se a consulta funcionar. Com `GET /` sem consulta, um servidor sem banco continua recebendo visitas. Cada servidor fica em seu próprio pool, ou no mesmo com limite de saúde 1. O monitor detecta pelo intervalo configurado, com mínimo de 60 s no Pro, 15 s no Business e 10 s no Enterprise. Sem nenhum pool saudável, como nos segundos da troca, o tráfego vai para o pool de fallback.

**Reconexão.** Depois de falhas de login, o pool do SqlClient repete o erro por 5 s, dobrando até 1 min. Por isso o site pode levar até 1 min a mais que a troca para voltar.

**Testes.** Agente com sockets reais: encaminhamento, troca de destino, mesma rota, geração antiga, cache com BIM fora, porta ocupada, destino fora do ar. SQL Server real: consulta pelo endereço fixo e troca. Domínio e serviço: validações, conferência, espera, servidor fora do ar, prazo. API por gRPC. Web: cartão e diálogo.

**Desempenho medido (29/12/2026).** Processo real do agente (sem BIM, só com a rota em disco) e SQL Server 2022 em container, na mesma máquina Linux de 4 vCPUs. Medições intercaladas.

| | Direto | Pelo agente |
|---|---|---|
| `SELECT 1`, uma conexão, p50 | 0,56 ms | 0,68 ms |
| `SELECT 1`, uma conexão, p99 | 1,21 ms | 1,56 ms |
| Abrir conexão nova, p50 | 8,3 ms | 9,2 ms |
| 32 conexões sem pausa (3 rodadas) | 9,9 a 11,5 mil consultas/s | 7,7 a 10,4 mil consultas/s |
| Resultado de 320 MB (3 rodadas) | 182 a 220 MB/s | 258 a 273 MB/s |

O custo é de cerca de 0,1 ms por ida ao banco. Página com 50 consultas em sequência: uns 6 ms a mais. No resultado grande o agente não limitou a vazão; a vantagem é efeito do ambiente de teste. Falta repetir em Windows, no servidor de verdade.

## 42. Versão do agente que muda a cada atualização (sprint 31)

**Problema (produção, 29/12/2026).** A coluna "Agente" da tela Servidores mostrava 1.0.0 nos cinco servidores, mesmo depois de várias atualizações. Causa: o agente informa a versão do próprio assembly em cada heartbeat e o BIM a grava corretamente, mas nenhum projeto nem build definia `<Version>`. Sem ela o .NET usa 1.0.0.

**D92.** A versão fica em `<Version>`, no `Bonomi.BIM.Agent.csproj`, no formato `1.<sprint>.<correção>`, começando em 1.31.0. Vale para os pacotes Windows e Linux e para a imagem Docker, sem parâmetro de build: a VPS recebe o código sem o `.git`, então a versão não pode vir do commit.

**D93.** A versão só sobe quando o agente muda. Assim, um número igual ao anterior quer dizer que não é preciso reinstalar. No PR, `deploy/agent/check_version.py` falha se mudou `Bonomi.BIM.Agent`, `Bonomi.BIM.Agent.SqlServer`, `Contracts/Agents` ou `Contracts/Protos` sem a versão ficar maior que a da base. Mudança em `Domain` ou no resto de `Contracts` que afete o agente não é detectada, porque essas pastas mudam mais por causa da API: suba a versão à mão.

**D94. Pacote antigo no cache da Cloudflare.** A URL `/agent/packages/bonomi-agent-win-x64.zip` não muda entre versões e a API não enviava `Cache-Control`; arquivos `.zip` e `.gz` entram no cache da Cloudflare por padrão. Depois de atualizar a VPS, o instalador poderia receber o pacote antigo e recusá-lo pelo SHA-256. Agora `/agent/*` responde `Cache-Control: no-store`, e `install.ps1` e `install.sh` baixam com `?sha256=<hash>`, o que também evita as cópias já guardadas.

**Transição.** Agente instalado antes desta versão continua informando 1.0.0 até ser atualizado.

**Testes.** Agente: a versão informada é maior que o padrão do .NET. Conferência: repositório git temporário com agente alterado com e sem versão nova, versão menor, versão removida, mudança fora do agente e base que avançou. Cache: cabeçalho nas rotas `/agent/*`; instaladores contra um servidor falso que devolve o pacote antigo na URL sem o SHA-256.
