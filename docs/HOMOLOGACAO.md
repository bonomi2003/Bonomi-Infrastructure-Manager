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

1. `cp deploy/.env.example deploy/.env` e troque todas as senhas (`POSTGRES_PASSWORD`, `BIM_ADMIN_PASSWORD`, `BIM_CA_PASSWORD`).
   Defina `BIM_AGENT_BIND` com o IP do BIM-01 no WireGuard (a 8443 só é publicada nele) e `BIM_HSTS=true`.
2. `docker compose -f deploy/docker-compose.yml up -d --build`.
3. No proxy TLS, encaminhe para o nginx (porta 8081). Confira com `ss -ltn` que a 8443 escuta só no IP do WireGuard.
4. Ajuste `Network__TrustedProxies` para o endereço do proxy, para a auditoria e o limite de login verem o IP real do operador.
5. Entre como SuperAdmin, cadastre o autenticador (MFA obrigatória) e crie os usuários: operadores, DBA e um **aprovador** diferente de quem pede o failover.
6. Em **Configurações**, cadastre o projeto e os ambientes (Produção, Homologação); ao cadastrar servidores e aplicações, escolha o ambiente.

## 3. Instalar os agentes

Para cada servidor, cadastre-o na tela **Servidores**: o BIM devolve o `ServerId` e um token de instalação de uso único.

Linux (systemd):

```bash
dotnet publish src/Bonomi.BIM.Agent -c Release -o /opt/bonomi-agent
# /etc/systemd/system/bonomi-agent.service: ExecStart=/opt/bonomi-agent/Bonomi.BIM.Agent, Type=notify,
# Environment=Agent__ServerId=... Agent__EnrollmentToken=... Agent__GrpcUrl=https://BIM-01:8443 Agent__StateDirectory=/var/lib/bonomi-agent
systemctl enable --now bonomi-agent
```

Windows (serviço):

```powershell
dotnet publish src/Bonomi.BIM.Agent -c Release -r win-x64 -o C:\BIM\Agent
sc.exe create "Bonomi Infrastructure Agent" binPath= "C:\BIM\Agent\Bonomi.BIM.Agent.exe" start= auto
# configure Agent:* em C:\BIM\Agent\appsettings.json (mesmas chaves do Linux) e inicie o serviço
```

Nos servidores SQL acrescente `Agent:SqlServer:ConnectionString`, `BackupDirectory`, `InboxDirectory` e
`LogIntervalSeconds=30` (tabelas no README). Nos servidores com Docker, `Agent:Docker:AllowOperations=true` só se os
operadores forem reiniciar containers pelo painel.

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
