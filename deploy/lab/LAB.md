# Laboratório do BIM

Sobe tudo em containers na sua máquina: PostgreSQL, API, painel web, dois SQL Server 2022 (SQL-01 e SQL-02)
e um agente para cada um. O SQL-01 já vem com o banco `LabDb`, que recebe uma linha nova a cada 5 segundos.

Requisitos: Docker Desktop (ou Docker Engine) com uns 6 GB de memória livres. As portas usadas são 8080, 8081,
14331 e 14332.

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
7. **Conferência final (opcional).** No SSMS, compare `SELECT COUNT(*) FROM LabDb.dbo.Pedidos` no SQL-01 com o
   SQL-02. Para ler o SQL-02 é preciso tirá-lo do modo restauração (`RESTORE DATABASE LabDb WITH RECOVERY`), o que
   encerra a réplica: faça só no fim.

## Desligar

- Parar mantendo os dados: `docker compose -f deploy/lab/docker-compose.yml stop`
- Apagar tudo, inclusive bancos e backups: `docker compose -f deploy/lab/docker-compose.yml down -v`

Este laboratório usa senhas fixas e desliga o MFA. Não use esta configuração em produção.
