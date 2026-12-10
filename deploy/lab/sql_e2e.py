"""Laboratório BIM: diagnóstico do SQL Server e banco novo (SDD §25.5), pela API, como um DBA faria.

  1. NOVO     cria o banco LabDiagNNNNN no SQL-01 pelo BIM e confere no SQL Server: FULL, AUTO_CLOSE OFF, PAGE_VERIFY CHECKSUM;
  2. OPCOES   liga AUTO_CLOSE direto no SQL Server: o BIM mostra o aviso e abre o alerta; "Corrigir opções" desliga e o alerta fecha;
  3. BLOQUEIO segura uma transação por 100 s e outra sessão espera: o BIM mostra as bloqueadas, abre o alerta
              sqlserver.blocking e o diagnóstico mostra a cadeia com a sessão raiz;
  4. PESADA   roda uma consulta pesada marcada: ela aparece no top por CPU;
  5. DEADLOCK força um deadlock entre duas sessões: ele aparece no diagnóstico com a vítima.
No fim o banco de teste é apagado direto no SQL Server (o BIM nunca apaga bancos).

Uso (laboratório no ar):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
    -v ./deploy/lab:/suite:ro bootstrap python -u /suite/sql_e2e.py
"""
import json, os, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from dr_suite import Session, ADMIN, container, docker, log, sql, wait  # noqa: E402

DB = f"LabDiag{int(time.time()) % 100000:05d}"
SERVER = "SQL-01"
admin = Session(ADMIN)
measured = {}


def sql_detached(query):
    """Roda no SQL-01 sem esperar (sessões que seguram ou esperam bloqueio)."""
    cmd = ["/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa", "-P",
           os.environ.get("LAB_SA_PASSWORD", "Lab!Sql-Senha-2026"), "-d", DB, "-Q", query]
    exec_id = json.loads(docker("POST", f"/containers/{container('sql01')}/exec", {"Cmd": cmd, "AttachStdout": True}))["Id"]
    docker("POST", f"/exec/{exec_id}/start", {"Detach": True})


def operation(accepted, timeout=180):
    def done():
        op = admin("GET", f"/operations/{accepted['operationId']}")
        return op if op["status"] in ("Succeeded", "Failed", "Expired", "Cancelled") else None
    op = wait(f"operação {accepted['operationType']}", done, timeout=timeout, every=2)
    if op["status"] != "Succeeded":
        raise SystemExit(f"{accepted['operationType']} terminou {op['status']}: {op.get('error')}")
    return json.loads(op["result"]) if op.get("result") else None


def database():
    return next((d for d in admin("GET", f"/databases?serverId={sid}") if d["name"] == DB), None)


def alert(rule):
    return next((a for a in admin("GET", "/alerts") if a["ruleKey"] == rule and DB in a["message"]), None)


def diagnose(kind, order=None):
    t = time.time()
    r = operation(admin("POST", f"/databases/servers/{sid}/diagnostics", {"kind": kind, "orderBy": order}))
    log(f"diagnóstico {kind} respondeu em {time.time() - t:.0f} s")
    return r


servers = {s["name"]: s for s in admin("GET", "/servers?pageSize=200")["items"]}
sid = servers[SERVER]["id"]

# 1. NOVO
t = time.time()
r = operation(admin("POST", f"/databases/servers/{sid}", {"name": DB, "recoveryModel": "FULL", "collation": None}))
log(f"NOVO: agente respondeu: {r['message']}")
d = wait("banco novo no inventário", database, timeout=180, every=5)
measured["novo_inventario_s"] = round(time.time() - t)
opts = sql("sql01", f"SET NOCOUNT ON; SELECT recovery_model_desc + '|' + CAST(is_auto_close_on AS varchar) + '|' + page_verify_option_desc FROM sys.databases WHERE name='{DB}'")
assert opts.splitlines()[0].strip() == "FULL|0|CHECKSUM", opts
log(f"NOVO: {DB} no SQL Server com {opts.strip()}; no BIM em {measured['novo_inventario_s']} s, avisos {d['optionWarnings']}")
sql("sql01", f"CREATE TABLE [{DB}].dbo.A (Id int PRIMARY KEY, V int); CREATE TABLE [{DB}].dbo.B (Id int PRIMARY KEY, V int); "
             f"INSERT [{DB}].dbo.A VALUES (1,0); INSERT [{DB}].dbo.B VALUES (1,0);")

# 2. OPCOES
sql("sql01", f"ALTER DATABASE [{DB}] SET AUTO_CLOSE ON")
t = time.time()
d = wait("aviso de AUTO_CLOSE", lambda: (x := database()) and "AUTO_CLOSE ligado" in x["optionWarnings"] and x, timeout=180, every=5)
a = wait("alerta sqlserver.auto-close", lambda: alert("sqlserver.auto-close"), timeout=180, every=5)
measured["autoclose_alerta_s"] = round(time.time() - t)
log(f"OPCOES: aviso {d['optionWarnings']}, alerta {a['level']} em {measured['autoclose_alerta_s']} s")
t = time.time()
r = operation(admin("POST", f"/databases/{d['id']}/fix-options"))
log(f"OPCOES: corrigido pelo agente: {r['changes']}")
wait("aviso sumir", lambda: (x := database()) and not x["optionWarnings"], timeout=180, every=5)
wait("alerta fechar", lambda: alert("sqlserver.auto-close") is None, timeout=180, every=5)
measured["autoclose_fechou_s"] = round(time.time() - t)
assert sql("sql01", f"SET NOCOUNT ON; SELECT is_auto_close_on FROM sys.databases WHERE name='{DB}'").splitlines()[0].strip() == "0"
log(f"OPCOES: alerta fechou {measured['autoclose_fechou_s']} s depois da correção")

# 3. BLOQUEIO
sql_detached("BEGIN TRAN; UPDATE dbo.A SET V = V + 1 WHERE Id = 1; WAITFOR DELAY '00:01:40'; ROLLBACK;")
time.sleep(2)
sql_detached("UPDATE dbo.A SET V = V - 1 WHERE Id = 1 /* bim-lab-bloqueada */")
t = time.time()
d = wait("bloqueio no inventário", lambda: (x := database()) and (x.get("blockedSessions") or 0) > 0 and x, timeout=120, every=5)
log(f"BLOQUEIO: {d['blockedSessions']} bloqueada(s), maior espera {d['longestBlockSeconds']} s")
chain = diagnose("blocking")["sessions"]
victim = next(s for s in chain if "bim-lab-bloqueada" in (s.get("text") or ""))
head = next(s for s in chain if s["sessionId"] == victim["blockedBy"])
assert head["isHeadBlocker"] and victim["database"] == DB, chain
log(f"BLOQUEIO: cadeia: sessão {victim['sessionId']} ({victim['waitType']}) esperando a raiz {head['sessionId']} ({head['text'][:40]}...)")
a = wait("alerta sqlserver.blocking", lambda: alert("sqlserver.blocking"), timeout=150, every=5)
measured["bloqueio_alerta_s"] = round(time.time() - t + 2)
log(f"BLOQUEIO: alerta {a['level']}: {a['message']} ({measured['bloqueio_alerta_s']} s depois do início)")
wait("bloqueio acabar e alerta fechar", lambda: alert("sqlserver.blocking") is None, timeout=300, every=10)
log("BLOQUEIO: transação desfeita, alerta fechado")

# 4. PESADA
sql("sql01", f"SELECT COUNT_BIG(*) /* bim-lab-pesada */ FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN (SELECT TOP 5 1 x FROM sys.all_objects) c")
top = diagnose("queries", "cpu")["queries"]
pos = next(i for i, q in enumerate(top) if "bim-lab-pesada" in q["text"])
log(f"PESADA: posição {pos + 1} de {len(top)} por CPU, {top[pos]['totalCpuMs']} ms de CPU")

# 5. DEADLOCK
sql_detached("BEGIN TRAN; UPDATE dbo.A SET V = 1 WHERE Id = 1; WAITFOR DELAY '00:00:05'; UPDATE dbo.B SET V = 1 WHERE Id = 1; COMMIT;")
sql_detached("BEGIN TRAN; UPDATE dbo.B SET V = 2 WHERE Id = 1; WAITFOR DELAY '00:00:05'; UPDATE dbo.A SET V = 2 WHERE Id = 1; COMMIT;")
time.sleep(15)
found = wait("deadlock no diagnóstico",
             lambda: next((x for x in diagnose("deadlocks")["deadlocks"] if any(p["database"] == DB for p in x["processes"])), None),
             timeout=120, every=10)
victims = [p for p in found["processes"] if p["victim"]]
assert len(found["processes"]) == 2 and len(victims) == 1, found
log(f"DEADLOCK: {found['at']}, vítima {victims[0]['id']}: {victims[0]['text'].strip()[:60]}")

sql("sql01", f"ALTER DATABASE [{DB}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DB}]")
log(f"banco {DB} apagado no SQL Server")
log("RESULTADO " + json.dumps(measured))
log("sql_e2e: todos os cenários passaram")
