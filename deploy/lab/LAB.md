# Laboratório do BIM

Sobe tudo em containers na sua máquina: PostgreSQL, API, painel web, dois SQL Server 2022 (SQL-01 e SQL-02),
um agente para cada um e uma testemunha (WITNESS-01, agente sem SQL que vota no quórum do failover). Uma aplicação
de teste cria o banco `LabDb` e grava uma linha a cada 5 segundos no endpoint de escrita que o BIM publica.

A aplicação de teste também publica health checks (`http://localhost:8090/health/live`, `/health/ready` e
`/health/dependencies`), e um receptor de webhook (`hooks`) registra as notificações do BIM.

Requisitos: Docker Desktop (ou Docker Engine) com uns 6 GB de memória livres. As portas usadas são 8080, 8081,
8090, 14331 e 14332.

## Subir

Na raiz do repositório:

```
docker compose -f deploy/lab/docker-compose.yml up -d --build
```

A primeira vez demora alguns minutos (compilação e download das imagens). Para acompanhar:
`docker compose -f deploy/lab/docker-compose.yml ps`. Os serviços `bootstrap` e `permissions` terminam sozinhos;
os outros ficam rodando.

| O quê | Endereço | Acesso |
|---|---|---|
| Painel | http://localhost:8081 | admin@lab.local / `Lab!Admin-Senha-2026` (sem MFA no laboratório) |
| API | http://localhost:8080 | |
| SQL-01 | localhost,14331 | sa / `Lab!Sql-Senha-2026` |
| SQL-02 | localhost,14332 | sa / `Lab!Sql-Senha-2026` |
| Aprovador de failover | painel | aprovador@lab.local / `Lab!Aprova-Senha-2026` |

> Se você já tinha o laboratório da versão anterior, recrie do zero (`down -v` e `up -d --build`): os bancos agora
> ficam em volumes e há serviços novos.

## Roteiro de teste

1. **Painel e agentes.** Entre no painel. Em Servidores, SQL-01 e SQL-02 aparecem como online, com heartbeat a
   cada 10 segundos.
2. **Containers.** Abra SQL-01 e veja a lista de containers do laboratório. Pare e inicie o container `bim-lab-writer-1`
   (é seguro: ele só insere linhas de teste).
3. **Bancos e backups.** Em Bancos, o `LabDb` do SQL-01 aparece com modelo FULL. Em até 1 minuto surge o primeiro
   backup completo e depois um backup de log a cada 30 segundos, todos com verificação.
4. **Sincronização.** Em Sincronização, clique em Novo grupo: primário SQL-01, banco `LabDb`, secundário SQL-02 e
   pasta de envio `/ship/sql02`. Em cerca de 30 segundos a réplica fica Saudável, e o atraso fica abaixo de 1 minuto.
5. **Pausa e retomada.** Pause o grupo, espere 2 minutos e veja o atraso crescer. Retome e veja a réplica alcançar o
   primário.
6. **BIM fora do ar.** Rode `docker compose -f deploy/lab/docker-compose.yml stop api`, espere 2 minutos e rode
   `... start api`. O histórico de backups não deve ter buracos e a réplica continua saudável.
7. **Configurar o failover.** Em Failover, clique em Configurar: endpoint `sql01:1433` para o SQL-01, `sql02:1433`
   para o SQL-02 e marque WITNESS-01 como testemunha. O quadro de quórum mostra 3 votantes (BIM, SQL-02 e WITNESS-01).
8. **Troca planejada.** Clique em Novo failover, marque Troca planejada, destino SQL-02, pasta de entrega no antigo
   primário `/ship/sql01`, Validar e Solicitar. Saia, entre como aprovador@lab.local e clique em Aprovar. Volte como
   admin e clique em Executar. Os passos aparecem um a um; em menos de 1 minuto o SQL-02 é o primário, o endpoint de
   escrita vira `sql02:1433` e o SQL-01 passa a ser a réplica. Nenhuma linha se perde (RPO 0).
9. **Queda do primário.** Com o SQL-02 primário, faça a troca planejada de volta para o SQL-01 (pasta `/ship/sql02`).
   Depois pare o primário: `docker compose -f deploy/lab/docker-compose.yml stop sql01`. Em cerca de 40 s o quórum
   chega a 3 de 3 votos. Peça um failover não planejado para o SQL-02 com o método "Serviço SQL parado e porta
   bloqueada" e uma evidência (por exemplo "docker stop sql01 no laboratório"), aprove como aprovador e execute.
10. **Antigo primário isolado (CT013).** Rode `... start sql01`. Em segundos o agente do SQL-01 coloca o `LabDb` em
    READ_ONLY: no SSMS (localhost,14331) um `INSERT` falha. O SQL-01 aparece como Isolado no painel.
11. **Reconstrução e volta.** Clique em Reconstruir ao lado do SQL-01 (pasta `/ship/sql01`), aprove e execute. O BIM
    guarda uma cópia do banco antigo em `preserved/` (as transações que não chegaram à réplica), recria a réplica a
    partir de um backup completo novo do SQL-02 e, quando ela fica saudável, você pode fazer a troca planejada de volta.

Os passos 7 a 11 também rodam sozinhos, pela API (o roteiro cria o grupo LAB se ele não existir):

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v ./deploy/lab/failover_e2e.py:/e2e.py:ro bootstrap python /e2e.py
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock -v ./deploy/lab/failover_e2e.py:/e2e.py:ro bootstrap python /e2e.py --unplanned
```

O primeiro faz a troca planejada ida e volta; o segundo para o SQL-01, faz o failover não planejado, confere o
READ_ONLY, reconstrói e volta.

### Aplicações, alertas e incidentes (sprint 7)

12. **Aplicação monitorada.** Em Aplicações aparece "Gravador LabDb" com Liveness, Readiness e Dependências, todas
    Saudáveis em até 30 s, com o tempo de resposta e a disponibilidade de 24 h.
13. **Queda e incidente.** Pare o SQL-01 (`docker compose -f deploy/lab/docker-compose.yml stop sql01`). Em cerca de
    1 minuto o Readiness fica Fora do ar e em Incidentes abre um incidente da aplicação. Veja as notificações chegando
    no receptor: `docker compose -f deploy/lab/docker-compose.yml logs -f hooks` (assinatura conferida).
14. **Tratar.** Abra o incidente, clique em Assumir, adicione uma nota e religue o SQL-01 (`... start sql01`). A
    aplicação volta e o incidente encerra sozinho; baixe o relatório em Markdown.
15. **Regras e canais.** Em Alertas ajuste um limite (por exemplo disco em 60 %) e veja o incidente de disco abrir.
    Configure e-mail ou Telegram com os seus dados e clique em Enviar teste.
16. **Manutenção e auditoria.** Em Aplicações, inicie uma manutenção de 10 min: o estado vira Manutenção e nenhum alerta
    é aberto. Em Auditoria filtre por ação `incident.` e exporte o CSV.

Os passos 12 a 16 também rodam sozinhos:

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock -v ./deploy/lab/monitoring_e2e.py:/e2e.py:ro bootstrap python /e2e.py
```

> Laboratório já criado antes do sprint 7: rode `docker compose -f deploy/lab/docker-compose.yml up -d --build`; o
> bootstrap cadastra a aplicação e o webhook sem apagar o resto.

### Testes de desastre e metas (sprint 8)

17. **Restauração isolada (CT019).** Em Bancos, abra o `LabDb` do SQL-01 e clique em Testar restauração: o agente
    restaura a cadeia em `LabDb__bim_restoretest`, roda o `DBCC CHECKDB`, conta as linhas e apaga o banco de teste.
18. **Falha simulada.** `curl -X POST "http://localhost:8090/fault?seconds=90"` faz o `/health/ready` do gravador
    responder 503 por 90 s: o incidente abre em menos de 45 s e encerra sozinho depois.
19. **Suíte completa.** Roda em sequência a observação de 3 min (frequência de log e RPO), a detecção de falha,
    CT005, CT006/CT007, CT018, CT019, a perda do datacenter primário (SQL-01 + agente, failover com quórum, RTO) e o
    failback. Leva cerca de 30 minutos e grava `deploy/lab/dr-report.md` e `dr-report.json` com medido × meta:

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock -v ./deploy/lab/dr_suite.py:/dr.py:ro -v ./deploy/lab:/report bootstrap python /dr.py
```

Para rodar só alguns cenários, acrescente os nomes ao final: `baseline detection ct005 ct006 ct018 ct019 ct004 ct017`
(`ct017` depende do `ct004`).

## Desligar

- Parar mantendo os dados: `docker compose -f deploy/lab/docker-compose.yml stop`
- Apagar tudo, inclusive bancos e backups: `docker compose -f deploy/lab/docker-compose.yml down -v`

Este laboratório usa senhas fixas e desliga o MFA. Não use esta configuração em produção.

## Failover automático (sprint 12, SDD §22)

Na tela **Failover**, o cartão "Failover automático" mostra o estado (Desligado, Monitorando, Suspeita de queda,
Bloqueado, Failover disparado). "Política automática" liga e ajusta (exige `sync.manage` e `failover.approve`; o
admin do laboratório tem os dois). Depois de um failover automático o grupo volta para manual.

Roteiro automático (queda curta sem failover, perda do primário e primário isolado da rede, cada um com failback),
com o laboratório no ar e o primário no SQL-01 (leva cerca de 25 min por causa do intervalo mínimo de 10 min entre failovers):

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \
  -v ./deploy/lab:/suite:ro bootstrap python -u /suite/auto_failover_e2e.py
```

## Envio direto entre agentes (sprint 13, SDD §23)

Os agentes do SQL-01 e do SQL-02 abrem um recebedor mTLS na porta 8444 (`Agent__Peer__Port`). Com o endereço do
agente configurado, o primário entrega os backups direto ao agente do secundário, sem pasta compartilhada.

Pela tela:
1. **Failover → Configurar**: preencha "Endereço do agente" de cada membro (`agent01:8444` e `agent02:8444`).
2. **Sincronização → Editar** o grupo: em "Forma de envio para SQL-02" escolha **Direto entre agentes (mTLS)** com
   `agent02:8444`. A coluna Secundário passa a mostrar `direto: agent02:8444`.
3. A troca planejada e a reconstrução não pedem mais pasta: o antigo primário volta como réplica pelo recebedor dele.

Roteiro automático (precisa do grupo LAB saudável com o SQL-01 primário):

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \
  -v ./deploy/lab:/suite:ro bootstrap python -u /suite/direct_shipping_e2e.py
```

Resultado na nuvem (2026-12-10): réplica restaurando pelo envio direto em 40 s, troca planejada para o SQL-02 com
RPO 0 e RTO 38 s, volta para o SQL-01 com RPO 0 e RTO 39 s.

Agentes com certificado emitido antes do sprint 13 renovam sozinhos no primeiro ciclo (o certificado novo vale também
como servidor) e só então aceitam conexões no recebedor.

## Docker completo (sprint 14, SDD §24)

Na tela **Containers**:
- O botão **Logs** traz as últimas linhas pedidas ao agente. Dá para escolher 200, 500 ou 2000 linhas e o período, e procurar no texto.
- O botão **Editar** muda CPUs, memória e a política de reinício sem recriar o container.
- O chip **Em loop** aparece quando o container reinicia 3 vezes ou mais em 10 minutos, ou fica em `restarting`. Ele também abre um incidente no servidor.
- Aba **Stacks**: os projetos do Compose. Aqui aparece o `bim-lab`, com iniciar, parar e reiniciar a stack toda.
- Aba **Volumes e redes**: escolha o servidor e clique em Consultar.

Roteiro automático. Ele edita o `writer` (deixa 1 CPU e 512 MB) e cria e apaga um container `bim-lab-crashloop`:

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \
  -v ./deploy/lab:/suite:ro bootstrap python -u /suite/docker_e2e.py
```

Resultado na nuvem (2026-12-10):
- logs em 6 s;
- 16 volumes e 4 redes;
- edição conferida no `docker inspect`;
- o loop detectado 30 s depois de criado;
- incidente crítico no SQL-01 em 40 s, fechado 20 s depois da remoção do container.

## Diagnóstico do SQL Server e novo banco (sprint 15, SDD §25)

Na tela **Bancos**:

- **Novo banco** cria um banco pelo agente, com AUTO_CLOSE desligado e PAGE_VERIFY CHECKSUM. O primeiro backup completo sai sozinho.
- Os chips mostram AUTO_CLOSE/AUTO_SHRINK ligados, PAGE_VERIFY diferente de CHECKSUM e sessões bloqueadas.
- **Corrigir opções** (ícone laranja na linha do banco) desliga o que estiver errado.
- **Diagnóstico SQL-01** abre as consultas pesadas (por CPU, duração ou leituras), a cadeia de bloqueio e os últimos deadlocks.

Roteiro automático (banco novo, AUTO_CLOSE, bloqueio de 100 s com alerta, consulta pesada e deadlock forçado; cerca de 4 min).
Ele cria um banco `LabDiagNNNNN` no SQL-01 e o apaga no fim:

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \
  -v ./deploy/lab:/suite:ro bootstrap python -u /suite/sql_e2e.py

## Ensaio de failover e checkpoint da auditoria (sprint 16, SDD §26)

- Na tela **Failover**, o botão **Ensaiar** mostra, etapa por etapa, o que uma troca planejada ou um failover faria agora. Ele mostra também o RTO e a perda estimados. Nada muda no grupo e nenhum comando vai para os agentes. Os ensaios ficam no histórico e na auditoria.
- Na tela **Auditoria**, **Verificar integridade** confere a cadeia e os checkpoints assinados, e **Baixar checkpoints** exporta as assinaturas com a chave pública. A chave e o `checkpoints.jsonl` ficam em `/var/lib/bim/keys/audit` (volume `bimkeys`).
- A retenção dos resultados brutos dos health checks é `Retention__HealthCheckDays` (padrão 7, de 1 a 90).

Roteiro automático (cerca de 1 min; para e religa o agent02):

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \
  -v ./deploy/lab:/suite:ro bootstrap python -u /suite/rehearsal_e2e.py
```

## Alertas por WhatsApp (sprint 17, SDD §27)

Na tela **Alertas**, o canal "WhatsApp (Evolution API)" pede a URL da Evolution API, o nome da instância, os destinos
(números com DDI, só dígitos, ou grupos `...@g.us`, separados por vírgula) e a API key. No laboratório o serviço
`hooks` faz o papel da Evolution API em `http://localhost:9000` com a chave `lab-evolution-chave`.

Roteiro automático (chave errada, teste, incidente real parando o SQL do gravador; desativa o canal no fim):

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \
  -v ./deploy/lab:/suite:ro bootstrap python -u /suite/whatsapp_e2e.py
```

Para usar a sua Evolution API de verdade, troque a URL, a instância, o destino e a chave na tela e clique em Testar.

## Backup externo: Acronis (sprint 18, SDD §28)

A página **Backup externo** mostra as máquinas do Acronis Cyber Protect Cloud, com estado, último backup com sucesso e
o servidor do BIM ligado pelo nome. No laboratório o serviço `hooks` imita a API do Acronis em `http://localhost:9000`
com o cliente de API `lab-acronis` / `lab-acronis-segredo` e três máquinas (sql-01, sql-02 e NOTEBOOK-LAB).

Roteiro automático (secret errado, sincronização, falha do backup do SQL-01 abrindo incidente e volta ao normal):

```
docker compose -f deploy/lab/docker-compose.yml run --rm -v ./deploy/lab:/suite:ro bootstrap python -u /suite/acronis_e2e.py
```

Para mudar o estado de uma máquina à mão: `POST http://api:9000/acronis/state` com
`{"sql-01.lab.local": {"status": "error", "hours": 60}}` (de outro container da rede do laboratório) e clicar em
"Sincronizar agora". Para usar a sua conta real, troque a URL, o client id e o secret na tela.

## Instalação do agente num servidor limpo (sprint 19, SDD §29)

A imagem da API leva os pacotes do agente (Windows, Linux x64 e ARM64) e o painel os serve em `http://localhost:8081/agent/packages`.
Depois de cadastrar um servidor, a tela **Servidores** mostra o comando pronto para Windows Server e para Linux.
O roteiro automático cadastra um servidor, roda o comando do Linux num Debian limpo (`cleanserver`), sobe o agente
instalado e espera ele ficar Online; no fim reexecuta o instalador (atualização) e remove o servidor de teste:

```
docker compose -f deploy/lab/docker-compose.yml --profile install-test up -d --build cleanserver
docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock -v ./deploy/lab:/suite:ro bootstrap python -u /suite/install_e2e.py
```
