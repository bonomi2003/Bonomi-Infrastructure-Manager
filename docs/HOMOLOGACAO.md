# Homologação do Fiado Digital (SDD §18.7)

Roteiro para instalar o BIM no ambiente de homologação da Bonomi, rodar os testes de desastre e preencher o aceite.
A execução depende do ambiente real (servidores, rede e provedor), por isso é feita pela equipe da Bonomi.
O mesmo roteiro já roda automático no laboratório (`deploy/lab/dr_suite.py`); aqui os passos são os do operador.

## 1. Pré-requisitos

| Item | Detalhe |
| --- | --- |
| Servidores | APP-01, APP-02, SQL-01, SQL-02 (2 vCPU / 8 GB) e BIM-01 (2 vCPU / 4 GB), como na seção 3 da especificação |
| BIM-01 independente | Não pode depender dos servidores que vai recuperar (outro host ou outro provedor). Se o BIM cair, as aplicações continuam funcionando |
| Testemunha | Um terceiro ponto de vista para o quórum: o próprio BIM-01 com um agente sem SQL Server, ou outro host leve |
| Rede privada | WireGuard ou VPC entre todos os servidores. A porta 8443 (gRPC mTLS dos agentes) só nessa rede |
| Portas | BIM-01: 443 (painel/API atrás do proxy TLS) para os operadores, 8443 só da rede privada. SQL-01/SQL-02: 1433 só da rede privada |
| Pasta de entrega | Em cada SQL Server, a pasta de entrada do outro precisa estar acessível (compartilhamento SMB ou NFS), ex.: `\\SQL-02\bim-inbox` |
| Fencing | Como isolar o primário antigo antes do failover não planejado: painel do provedor (desligar a VM ou bloquear a porta 1433 no firewall). Defina quem faz e onde fica a evidência |
| SQL Server | Bancos em recuperação `FULL`; login do agente com permissão de backup, restore e `ALTER DATABASE` |
| E-mail / Telegram | Conta SMTP e/ou bot do Telegram para os canais de notificação |
| TLS | Certificado válido para o domínio do painel (proxy reverso na frente do nginx) |

## 2. Instalar o control plane (BIM-01)

Cenário da Bonomi: BIM-01 numa VPS da Oracle Cloud (ARM A1.Flex, Linux, Docker), atrás do Cloudflare; agentes nos
servidores dedicados Windows Server (IIS + SQL Server) de outro provedor. O painel passa pelo Cloudflare; a porta 8443
(agentes, mTLS) **não** passa pelo Cloudflare: ela vai por um túnel WireGuard entre a VPS e os servidores.

### 2.1 WireGuard (rede privada 10.8.0.0/24)

| Máquina | IP no túnel |
| --- | --- |
| BIM-01 (Oracle) | 10.8.0.10 |
| Servidores Windows | 10.8.0.21, 10.8.0.22, 10.8.0.23 |

1. Na VPS: `sudo apt install wireguard` (ou `dnf install wireguard-tools` no Oracle Linux), `wg genkey | tee priv | wg pubkey > pub`.
   `/etc/wireguard/wg0.conf` com `Address = 10.8.0.10/24`, `ListenPort = 51820` e um `[Peer]` por servidor
   (`PublicKey`, `AllowedIPs = 10.8.0.2X/32`). `sudo systemctl enable --now wg-quick@wg0`.
2. Na Oracle Cloud libere **UDP 51820** na Security List/NSG da sub-rede, e no firewall da VPS
   (`sudo iptables -I INPUT -p udp --dport 51820 -j ACCEPT` ou `firewall-cmd`; a imagem Ubuntu da Oracle traz regras
   iptables próprias, então salve com `netfilter-persistent save`).
3. Em cada Windows Server instale o WireGuard para Windows, crie o túnel com `Address = 10.8.0.2X/24` e um `[Peer]` para a
   VPS (`Endpoint = <IP público da VPS>:51820`, `AllowedIPs = 10.8.0.0/24`, `PersistentKeepalive = 25`) e ative-o como serviço.
4. Conferir: do Windows, `Test-NetConnection 10.8.0.10 -Port 22` responde; da VPS, `ping 10.8.0.21`.

### 2.2 BIM pelo Docker

1. `cp deploy/.env.example deploy/.env` e troque todas as senhas (`POSTGRES_PASSWORD`, `BIM_ADMIN_PASSWORD`, `BIM_CA_PASSWORD`).
   Ajuste `BIM_AGENT_BIND=10.8.0.10`, `BIM_GATEWAY_NAMES=10.8.0.10` e `BIM_AGENT_URL=https://10.8.0.10:8443`.
2. HTTPS do painel, uma das duas formas:
   - **nginx que já existe na VPS** (com o Cloudflare Origin Certificate): crie um `server` para o domínio do BIM com
     `location / { proxy_pass http://127.0.0.1:8081; proxy_set_header Host $host; proxy_set_header X-Forwarded-For $http_cf_connecting_ip; proxy_set_header X-Forwarded-Proto https; proxy_http_version 1.1; proxy_set_header Upgrade $http_upgrade; proxy_set_header Connection $http_connection; proxy_read_timeout 3600s; client_max_body_size 10m; }`
     e suba com `docker compose -f deploy/docker-compose.yml up -d --build`.
   - **Caddy do BIM** (portas 80/443 livres): copie o Origin Certificate para `deploy/certs/origin.pem` e `origin.key`,
     deixe `BIM_TLS=/certs/origin.pem /certs/origin.key` e suba com `docker compose -f deploy/docker-compose.yml --profile https up -d --build`.
     Sem Cloudflare, use `BIM_TLS=seu-email` e o certificado sai sozinho pelo Let's Encrypt.
3. No Cloudflare: registro do domínio do BIM com proxy ligado, SSL/TLS em **Full (strict)**. Se o *Bot Fight Mode* estiver
   ligado, crie uma regra que libere `/agent/*` e `/api/v1/agents/*` (o instalador e o registro dos agentes não são navegadores).
4. A imagem da API leva os pacotes do agente (Windows e Linux): a primeira construção na VPS ARM demora (três publicações do agente).
   Confira com `curl https://bim.suaempresa.com.br/agent/packages`.
5. Confira com `ss -ltn` que a 8443 escuta só em 10.8.0.10 e que a 8080 não aparece. Na Oracle, **não** abra a 8443 na Security List.
6. Entre como SuperAdmin, cadastre o autenticador (MFA obrigatória) e crie os usuários: operadores, DBA e um **aprovador** diferente de quem pede o failover.
7. Em **Configurações**, cadastre o projeto e os ambientes (Produção, Homologação); ao cadastrar servidores e aplicações, escolha o ambiente.

## 3. Instalar os agentes

1. Na tela **Servidores**, clique em **Novo servidor** (IP privado = IP do servidor no WireGuard). O BIM mostra o comando pronto
   (aba **Windows Server**), com o endereço do painel, o canal dos agentes (`https://10.8.0.10:8443`), o `ServerId` e o token de uso único.
2. No servidor, abra o **PowerShell como Administrador** e cole o comando. O instalador baixa o pacote do BIM, confere o SHA-256,
   instala em `C:\Program Files\Bonomi\Agent`, grava `C:\ProgramData\Bonomi\Agent\agent.json` (só SYSTEM e Administradores)
   e cria o serviço **Bonomi Infrastructure Agent** (LocalSystem, automático, reinicia sozinho). Em poucos segundos o servidor fica **Online**.
3. Nos servidores com SQL Server, rode o mesmo comando de novo acrescentando (o que já estava configurado é mantido):

```powershell
... -SqlConnection "Server=localhost;User Id=bim_agent;Password=<senha>;TrustServerCertificate=True" `
    -BackupDirectory D:\BIM\Backups -InboxDirectory D:\BIM\Inbox -ShippingRoots D:\BIM -PeerPort 8444 -PeerAllowFrom 10.8.0.0/24
```

   `-PeerPort` liga o envio direto de backups entre os agentes pela rede privada (SDD §23) e abre a porta no firewall do
   Windows só para o túnel. Para atualizar o agente depois, basta rodar o comando sem `-Token`. Para remover: `-Uninstall`.
   `-DryRun` mostra o que seria feito sem alterar nada.

Linux (se houver): aba **Linux** da mesma tela (`curl ... | sudo sh -s -- ...`, serviço systemd `bonomi-agent`, configuração em
`/etc/bonomi-agent/agent.json`).

### 3.1 Login do agente no SQL Server (privilégio mínimo)

O agente não precisa de `sysadmin`. Rode como administrador do SQL Server, troque a senha e repita a parte do `db_backupoperator`
para cada banco novo (ou use `sysadmin` se preferir simplicidade e aceitar o risco):

```sql
CREATE LOGIN bim_agent WITH PASSWORD = '<senha-forte>', CHECK_POLICY = ON;
ALTER SERVER ROLE dbcreator ADD MEMBER bim_agent;        -- RESTORE (também sobre banco existente), CREATE e ALTER DATABASE
GRANT VIEW SERVER STATE TO bim_agent;                    -- monitor, bloqueios, consultas pesadas, deadlocks (system_health)
GRANT VIEW ANY DEFINITION TO bim_agent;
USE msdb; CREATE USER bim_agent FOR LOGIN bim_agent; ALTER ROLE db_datareader ADD MEMBER bim_agent;  -- histórico de backups
-- em cada banco do usuário:
DECLARE @db sysname, @sql nvarchar(max);
DECLARE c CURSOR FOR SELECT name FROM sys.databases WHERE database_id > 4 AND state_desc = 'ONLINE';
OPEN c; FETCH NEXT FROM c INTO @db;
WHILE @@FETCH_STATUS = 0 BEGIN
  SET @sql = N'USE ' + QUOTENAME(@db) + N'; IF USER_ID(''bim_agent'') IS NULL CREATE USER bim_agent FOR LOGIN bim_agent; ALTER ROLE db_backupoperator ADD MEMBER bim_agent;';
  EXEC (@sql); FETCH NEXT FROM c INTO @db;
END; CLOSE c; DEALLOCATE c;
```

A conta de serviço do SQL Server precisa de escrita em `BackupDirectory` e leitura em `InboxDirectory`.

Conferir: todos os agentes **Online** no dashboard, certificados emitidos e métricas chegando.

## 4. Configurar o Fiado Digital no BIM

1. **Sincronização:** grupo `FIADO` com SQL-01 primário, banco `FiadoDigital`, SQL-02 secundário com a pasta de entrega; endpoints SQL e a testemunha em **Failover → configurações**. Esperar o grupo **Saudável**.
2. **Aplicações:** cadastrar o Fiado Digital com `/health/live`, `/health/ready` e `/health/dependencies` de APP-01 e APP-02 (intervalo 15 s).
3. **Canais:** e-mail e Telegram com **Testar** dando certo; webhook se houver integração.
4. **Regras de alerta:** revisar os limites padrão (CPU, memória, disco, atraso, agente sem comunicação).

## 5. Testes de aceite

Rode em janela combinada, com a equipe do Fiado Digital avisada. Anote horários e o resultado na planilha da seção 6.

| # | Cenário | Como provocar | Esperado |
| --- | --- | --- | --- |
| H1 | Frequência de log e RPO normal | Observar o grupo por 10 min (tela Sincronização) e os backups do `FiadoDigital` (tela Bancos) | Logs a cada ~30 s; atraso máximo ≤ 60 s |
| H2 | Detecção de falha da aplicação | Parar o container da aplicação em APP-01 | Incidente aberto em ≤ 45 s; notificação no e-mail/Telegram |
| H3 | CT005 secundário fora | Parar o serviço do SQL Server do SQL-02 | Primário continua atendendo; alerta de atraso; ao religar, volta a Saudável sozinho |
| H4 | CT006/CT007 comunicação interrompida | Bloquear a rede do SQL-02 por 2 min | Alerta de agente sem comunicação; ao liberar, pendências processadas em ordem |
| H5 | CT018 disco cheio | Baixar o limite da regra de disco abaixo do uso atual | Alerta abre; ao voltar o limite, encerra |
| H6 | CT019 restauração isolada | Tela Bancos → `FiadoDigital` → Testar restauração | Sucesso, CHECKDB sem erros, banco de teste apagado |
| H7 | CT004/CT016/CT023 perda do primário | Desligar a VM do SQL-01 pelo provedor (fencing) | Quórum atingido; failover aprovado por outra pessoa; RTO ≤ 5 min; aplicação gravando no SQL-02 |
| H8 | CT013 primário antigo volta | Religar o SQL-01 | O agente deixa o banco `READ_ONLY`; nenhuma gravação nele |
| H9 | CT017 failback | Failover → Reconstruir SQL-01 e depois troca planejada de volta | SQL-01 primário de novo, sem perda de dados |
| H11 | RF074 ponto no tempo | Anotar a hora, apagar uma linha de teste numa tabela de teste do `FiadoDigital`; Bancos → Restaurar a ponto no tempo, com a hora anotada | Banco novo com a linha; CHECKDB OK; `FiadoDigital` intacto. Apagar a cópia no fim |
| H12 | RF071 Acronis (SDD §28) | No console do Acronis Cyber Protect Cloud, criar um cliente de API só leitura; Backup externo → Configurar com a URL do datacenter, client id e secret; Testar conexão e Sincronizar agora | As máquinas do Acronis aparecem com estado e último backup iguais ao console; as que têm o mesmo nome dos servidores do BIM ficam ligadas. Opcional: pausar um plano por 26 h e ver o alerta |
| H10 | Auditoria | Tela Auditoria, filtro do período dos testes, exportar CSV | Todas as ações acima registradas; cadeia válida |

## 6. Planilha de aceite

| Meta (seção 23) | Valor | Medido | Aprovado | Evidência |
| --- | --- | --- | --- | --- |
| Frequência de backup de log | 30 s (p95 ≤ 35 s) | | | H1 |
| RPO em condições normais | ≤ 60 s | | | H1 |
| Detecção de falha de aplicação | ≤ 45 s | | | H2 |
| RTO após decisão de promoção | ≤ 5 min | | | H7 (`RTO observado` na operação) |
| Disponibilidade da aplicação | 99,9 % | | | Aplicações → disponibilidade 7 dias, após uma semana sem testes |
| Restauração isolada | sucesso semanal | | | H6 |
| Recuperação a ponto no tempo | segundo pedido | | | H11 |
| Retenção de auditoria / métricas | 365 / 30 / 365 dias | n/a | testes automatizados | CI |

| Cenário | Data/hora | Responsável | Resultado | Observações |
| --- | --- | --- | --- | --- |
| H1 a H12 | | | | |

Aceite: ______________________ (Bonomi)   Data: ___/___/______

## 7. Depois da homologação

- Teste de restauração semanal: hoje é disparado pelo botão ou pela API (`POST /databases/{id}/restore-tests`); o agendamento automático semanal fica para a próxima fase.
- Pendências R1 a R4 do `docs/PENTEST.md`.
