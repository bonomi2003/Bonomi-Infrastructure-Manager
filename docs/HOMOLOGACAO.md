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
3. Nos servidores com SQL Server, marque **Servidor com SQL Server** antes de copiar o comando (acrescenta `-SqlServer`). Um
   comando só (SDD §30, D59): detecta a instância, usa a autenticação do Windows do serviço (sem senha), cria `C:\BIM\Backups`
   e `C:\BIM\Inbox` com escrita para a conta do SQL Server, libera o envio direto (8444) só para a rede do túnel e aplica as
   permissões do agente no SQL (seção 3.1) com o seu usuário. Se você não for administrador do SQL, ele avisa e deixa o script
   em `C:\ProgramData\Bonomi\Agent\sql-setup.sql` para rodar no SSMS. Outro disco: `-DataRoot D:\BIM`; instância nomeada:
   `-SqlInstance NOME`.
4. Na tela **Bancos**, marque "Mostrar outros bancos do servidor", abra a **Política** do banco que o BIM vai proteger e ligue
   **Backup automático pelo BIM** (D55). Os demais bancos ficam só monitorados e ocultos por padrão.

   Para atualizar o agente depois, basta rodar o comando sem `-Token`. Para remover: `-Uninstall`. `-DryRun` mostra o que seria
   feito sem alterar nada. Cada opção também pode ser passada à mão (`-SqlConnection`, `-BackupDirectory`, `-InboxDirectory`,
   `-ShippingRoots`, `-PeerPort`, `-PeerAllowFrom`, `-Databases`).

Linux (se houver): aba **Linux** da mesma tela (`curl ... | sudo sh -s -- ...`, serviço systemd `bonomi-agent`, configuração em
`/etc/bonomi-agent/agent.json`; bancos com `--database Nome`, uma vez por banco).

### 3.1 Login do agente no SQL Server (privilégio mínimo)

O `-SqlServer` aplica isto sozinho; o script fica aqui para conferência ou para rodar à mão. O agente não precisa de `sysadmin` (SDD §30, D57). No Windows, o recomendado é a autenticação integrada do serviço do agente
(LocalSystem), sem senha gravada e funcionando mesmo com o SQL Server só em "Autenticação do Windows" (D58). Rode como
administrador do SQL Server:

```sql
CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS;           -- pule se já existir
ALTER SERVER ROLE dbcreator ADD MEMBER [NT AUTHORITY\SYSTEM];   -- RESTORE (também sobre banco existente), CREATE e ALTER DATABASE
GRANT VIEW SERVER STATE TO [NT AUTHORITY\SYSTEM];               -- monitor, bloqueios, consultas pesadas, deadlocks (system_health)
GRANT VIEW ANY DEFINITION TO [NT AUTHORITY\SYSTEM];
USE msdb; IF USER_ID('NT AUTHORITY\SYSTEM') IS NULL CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM];
ALTER ROLE db_datareader ADD MEMBER [NT AUTHORITY\SYSTEM];     -- histórico de backups
-- em cada banco com backup automático (no secundário, depois que a réplica existir não precisa: ela é restaurada):
USE FiadoDigital; IF USER_ID('NT AUTHORITY\SYSTEM') IS NULL CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM];
ALTER ROLE db_backupoperator ADD MEMBER [NT AUTHORITY\SYSTEM];
```

Alternativa com senha: o mesmo script trocando `[NT AUTHORITY\SYSTEM]` por um login `bim_agent`
(`CREATE LOGIN bim_agent WITH PASSWORD = '<senha-forte>', CHECK_POLICY = ON`) e `-SqlConnection "Server=localhost;User Id=bim_agent;Password=...;TrustServerCertificate=True"`.
Exige o modo misto ("Autenticação do SQL Server e do Windows"); sem ele o log do agente mostra o erro 18456.
`GRANT EXECUTE ON xp_create_subdir` **não** adianta: a rotina exige `sysadmin` mesmo com o GRANT, por isso o agente cria a pasta.

A conta de serviço do SQL Server precisa de escrita em `BackupDirectory` e leitura em `InboxDirectory`.

**Convivência com outra ferramenta de backup (ex.: Acronis).** Backups completos de outra ferramenta não atrapalham a cadeia
do BIM (D56: a base é sempre um completo do próprio BIM). Mas a ferramenta **não pode fazer backup de log nem truncar o log**
dos bancos protegidos pelo BIM (no Acronis, opção "Truncate logs" desligada); se puder, configure os completos dela como
`COPY_ONLY`, para não mudar a base dos diferenciais. Para conferir o que ela faz:
`SELECT TOP 20 backup_finish_date, type, is_copy_only, user_name FROM msdb.dbo.backupset WHERE database_name = 'FiadoDigital' ORDER BY 1 DESC;`
(`L` feito por outro usuário = alguém mexendo no log). Os logs do agente no Windows ficam no Visualizador de Eventos
(Aplicativo, origem com "Bonomi").

Conferir: todos os agentes **Online** no dashboard, certificados emitidos e métricas chegando.

## 4. Configurar o Fiado Digital no BIM

1. **Sincronização:** grupo `FIADO` com SQL-01 primário, banco `FiadoDigital`, SQL-02 secundário com a pasta de entrega; endpoints SQL e a testemunha em **Failover → configurações**. Esperar o grupo **Saudável**.
2. **Aplicações:** cadastrar o Fiado Digital com `/health/live`, `/health/ready` e `/health/dependencies` de APP-01 e APP-02 (intervalo 15 s).
3. **Canais:** e-mail e Telegram com **Testar** dando certo; webhook se houver integração.
4. **Regras de alerta:** revisar os limites padrão (CPU, memória, disco, atraso, agente sem comunicação).

### 4.1 Endereço SQL fixo (SDD §41)

Antes de começar, em cada servidor que recebe o site:

- Rode `dotnet --list-runtimes` e confira se aparece `Microsoft.AspNetCore.App` na versão principal que o site usa (ex.: 10.x). No IIS, instale o **ASP.NET Core Hosting Bundle** dessa versão, e não só o runtime: sem ele o site falha com `Could not find 'aspnetcorev2_inprocess.dll'`.
- Abra o site direto no servidor, sem passar pelo balanceador. Página no ar pela Cloudflare não prova que todos os servidores funcionam.
- Meça, do servidor do site, o tempo para abrir uma conexão na porta do SQL de cada membro pelo IP do WireGuard e pelo IP público. Com o WireGuard só pela VPS (seção 2.1), o tráfego entre dois servidores passa por ela, e cada consulta paga essa distância. Se o tempo pelo WireGuard for bem maior, crie antes um `[Peer]` direto entre os servidores (`AllowedIPs` com o `/32` do outro e `Endpoint` com o IP público dele).

Faça antes da primeira troca de primário, nesta ordem:

1. Atualize o BIM e depois os agentes dos servidores onde o site roda, um por vez.
2. Em **Failover > Configurar**, preencha o endpoint SQL de cada membro com o IP do WireGuard (ex.: `10.8.0.11:1433`). Cada servidor do site precisa alcançar a porta do SQL de todos os membros; libere no firewall só para a rede `10.8.0.0/24`.
3. No cartão **Endereço SQL fixo**, clique em **Ligar endereço fixo** e marque os servidores do site. Espere **Pronto**, sem aviso, em todos.
4. No primário, rode `deploy/sql/copiar-login.sql` e execute o comando gerado nos outros SQL. Confira a coluna `perfis_de_servidor_nao_copiados`.
5. Troque a string de conexão de um servidor por vez, com ele fora do balanceamento: `Server=127.0.0.1,14330`, com login SQL. Banco, usuário e senha não mudam. Se a string usa `Encrypt=True`, o certificado precisa valer para `127.0.0.1` ou a string precisa de `TrustServerCertificate=True`.
6. Teste o site naquele servidor (login, uma consulta e um cadastro). Confira no primário, em `sys.dm_exec_sessions`, uma sessão do próprio site (`program_name` do site, ex.: `EFCore/…`) vinda dele: o número de conexões do cartão também conta o SSMS. Só então devolva-o ao balanceamento e repita no outro.
7. Na Cloudflare, aponte o monitor para uma página que consulte o banco e responda 200 só se a consulta funcionar.
8. Rode **Ensaiar** e só então peça a troca planejada.

Para voltar atrás, restaure a string de conexão anterior antes de desligar o endereço fixo.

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
