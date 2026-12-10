"""Laboratório BIM: suíte de desastre do sprint 8 (SDD §18.6), pela API, como um operador faria.

Mede as metas da seção 23 (SDD §18.1) e roda os cenários de falha em sequência:
  1. frequência de backup de log e RPO normal (observação de 3 min);
  2. detecção de falha da aplicação (POST /fault no gravador força 503 no /health/ready);
  3. CT005 secundário fora (para o SQL-02);
  4. CT006/CT007 comunicação interrompida (pausa o agente do SQL-02 e retoma);
  5. CT018 disco cheio (baixa o limite da regra de disco abaixo do uso atual e volta);
  6. CT019 restauração isolada do LabDb;
  7. CT004/CT016/CT023 perda do datacenter primário (para SQL-01 e o agente dele, failover com quórum, RTO medido);
  8. CT017 failback (reconstrução do SQL-01 e troca planejada de volta).
Grava dr-report.json e dr-report.md em LAB_REPORT_DIR (padrão /report, ou a pasta atual se não existir).

Uso (na raiz do repositório, laboratório já no ar e bootstrap do sprint 7 feito):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
    -v ./deploy/lab/dr_suite.py:/dr.py:ro -v ./deploy/lab:/report bootstrap python /dr.py
  Para rodar só alguns cenários: python /dr.py baseline detection ct019
Testes das funções de cálculo: python -m doctest deploy/lab/dr_suite.py
"""
import http.client, json, math, os, socket, sys, time, urllib.request, urllib.error
from datetime import datetime, timezone

API = os.environ.get("BIM_API", "http://api:8080") + "/api/v1"
WRITER = os.environ.get("LAB_WRITER", "http://writer:8090")
ADMIN = (os.environ.get("BIM_ADMIN_EMAIL", "admin@lab.local"), os.environ.get("BIM_ADMIN_PASSWORD", "Lab!Admin-Senha-2026"))
APPROVER = (os.environ.get("BIM_APPROVER_EMAIL", "aprovador@lab.local"), os.environ.get("BIM_APPROVER_PASSWORD", "Lab!Aprova-Senha-2026"))
PROJECT = os.environ.get("LAB_COMPOSE_PROJECT", "bim-lab")
APP_NAME = "Gravador LabDb"
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
T0 = time.time()

# Metas da SDD §18.1 (seção 23 da especificação).
TARGETS = {
    "log_backup_p95_seconds": ("Frequência de backup de log (p95)", 35, "<="),
    "rpo_normal_seconds": ("RPO em condições normais", 60, "<="),
    "detection_seconds": ("Detecção de falha de aplicação", 45, "<="),
    "rto_seconds": ("RTO após decisão de promoção", 300, "<="),
    "rpo_unplanned_seconds": ("Perda real no failover não planejado (RPO)", 60, "<="),
}


# ---------------------------------------------------------------- cálculo (sem rede, testado com doctest)

def percentile(values, p):
    """Percentil pelo método do posto mais próximo.

    >>> percentile([30, 31, 30, 29, 60], 95)
    60
    >>> percentile([30, 31, 30, 29, 32, 30, 30, 31, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30], 95)
    31
    >>> percentile([], 95) is None
    True
    """
    if not values:
        return None
    ordered = sorted(values)
    return ordered[max(0, math.ceil(p / 100 * len(ordered)) - 1)]


def intervals(timestamps):
    """Intervalos em segundos entre instantes consecutivos (em qualquer ordem).

    >>> intervals(["2026-12-10T10:00:30+00:00", "2026-12-10T10:00:00+00:00", "2026-12-10T10:01:01+00:00"])
    [30.0, 31.0]
    """
    ts = sorted(datetime.fromisoformat(t.replace("Z", "+00:00")) for t in timestamps)
    return [round((b - a).total_seconds(), 1) for a, b in zip(ts, ts[1:])]


def evaluate(measured):
    """Compara o medido com as metas: lista de (chave, nome, medido, meta, aprovado). Medida ausente reprova.

    >>> [(k, ok) for k, _, _, _, ok in evaluate({"rpo_normal_seconds": 42, "rto_seconds": 301})]
    [('log_backup_p95_seconds', False), ('rpo_normal_seconds', True), ('detection_seconds', False), ('rto_seconds', False), ('rpo_unplanned_seconds', False)]
    """
    rows = []
    for key, (name, target, op) in TARGETS.items():
        value = measured.get(key)
        ok = value is not None and (value <= target if op == "<=" else value >= target)
        rows.append((key, name, value, target, ok))
    return rows


def markdown(report):
    """Resumo em Markdown: metas e cenários.

    >>> md = markdown({"startedAt": "x", "finishedAt": "y", "measured": {"rpo_normal_seconds": 20}, "scenarios": [
    ...     {"id": "CT005", "name": "Secundário fora", "passed": True, "details": {"a": 1}}]})
    >>> "| RPO em condições normais | 20 s | ≤ 60 s | sim |" in md and "| CT005 | Secundário fora | sim |" in md
    True
    """
    lines = ["# Suíte de desastre (SDD §18.6)", "", f"Início {report['startedAt']}, fim {report['finishedAt']}.", "",
             "## Metas da seção 23", "", "| Meta | Medido | Meta | Aprovado |", "| --- | --- | --- | --- |"]
    for _, name, value, target, ok in evaluate(report["measured"]):
        lines.append(f"| {name} | {'—' if value is None else f'{value:g} s'} | ≤ {target} s | {'sim' if ok else 'NÃO'} |")
    lines += ["", "## Cenários", "", "| Cenário | Descrição | Aprovado | Detalhes |", "| --- | --- | --- | --- |"]
    for s in report["scenarios"]:
        details = "; ".join(f"{k}={v}" for k, v in s.get("details", {}).items())
        lines.append(f"| {s['id']} | {s['name']} | {'sim' if s['passed'] else 'NÃO'} | {details} |")
    return "\n".join(lines) + "\n"


# ---------------------------------------------------------------- acesso à API, ao gravador e ao Docker

def log(msg):
    print(f"[{time.time() - T0:6.0f}s] {msg}", flush=True)


def request(method, url, body=None, token=None):
    req = urllib.request.Request(url, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with OPENER.open(req, timeout=30) as r:
            text = r.read()
            return json.loads(text) if text else None
    except urllib.error.HTTPError as e:
        raise SystemExit(f"{method} {url} -> {e.code}: {e.read().decode()}")


class Session:
    """Token que se renova sozinho (a suíte dura mais que a validade do token de acesso)."""
    def __init__(self, cred):
        self.cred, self.token, self.at = cred, None, 0.0

    def __call__(self, method, path, body=None):
        if not self.token or time.time() - self.at > 600:
            self.token = request("POST", API + "/auth/login", {"email": self.cred[0], "password": self.cred[1]})["accessToken"]
            self.at = time.time()
        return request(method, API + path, body, self.token)


def wait(what, check, timeout=300, every=5):
    end = time.time() + timeout
    while time.time() < end:
        value = check()
        if value:
            return value
        time.sleep(every)
    raise TimeoutError(f"tempo esgotado esperando: {what}")


class DockerConnection(http.client.HTTPConnection):
    def __init__(self):
        super().__init__("docker", timeout=120)

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.connect("/var/run/docker.sock")


def docker(method, path, body=None):
    c = DockerConnection()
    c.request(method, path, json.dumps(body) if body is not None else None, {"Content-Type": "application/json"})
    r = c.getresponse()
    data = r.read()
    if r.status >= 400 and r.status != 304:
        raise SystemExit(f"docker {method} {path} -> {r.status}: {data[:300]}")
    return data


def container(service):
    return f"{PROJECT}-{service}-1"


def sql(service, query):
    cmd = ["/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa", "-P",
           os.environ.get("LAB_SA_PASSWORD", "Lab!Sql-Senha-2026"), "-h", "-1", "-W", "-Q", query]
    exec_id = json.loads(docker("POST", f"/containers/{container(service)}/exec", {"Cmd": cmd, "AttachStdout": True, "Tty": True}))["Id"]
    return docker("POST", f"/exec/{exec_id}/start", {"Detach": False, "Tty": True}).decode(errors="replace").strip()


# ---------------------------------------------------------------- suíte

class Suite:
    def __init__(self):
        self.admin, self.approver = Session(ADMIN), Session(APPROVER)
        self.measured, self.scenarios = {}, []
        self.servers = {s["name"]: s for s in self.admin("GET", "/servers?pageSize=200")["items"]}
        self.app = next((a for a in self.admin("GET", "/applications") if a["name"] == APP_NAME), None)
        if not self.app:
            raise SystemExit(f"aplicação {APP_NAME} não cadastrada: rode o bootstrap do sprint 7")
        self.gid = self.ensure_group()

    def sid(self, name):
        return self.servers[name]["id"]

    def group(self):
        return next(g for g in self.admin("GET", "/sync-groups") if g["name"] == "LAB")

    def healthy(self, quiet=False):
        g = self.group()
        reps = [(r["serverName"], r["state"], r["lagSeconds"], r["pendingFiles"]) for r in g["replicas"]]
        if not quiet:
            log(f"grupo {g['state']}, primário {g['primaryServerName']}, réplicas {reps}")
        return g if g["state"] == "Healthy" and all(r[1] == "Healthy" for r in reps) else None

    def ensure_group(self):
        if not any(g["name"] == "LAB" for g in self.admin("GET", "/sync-groups")):
            self.admin("POST", "/sync-groups", {"name": "LAB", "primaryServerId": self.sid("SQL-01"), "databases": ["LabDb"],
                                                "secondaries": [{"serverId": self.sid("SQL-02"), "shippingPath": "/ship/sql02"}],
                                                "synchronizationIntervalSeconds": 10})
            log("grupo LAB criado")
        g = self.group()
        self.admin("PUT", f"/sync-groups/{g['id']}/failover-settings",
                   {"endpoints": [{"serverId": self.sid("SQL-01"), "sqlEndpoint": "sql01:1433"},
                                  {"serverId": self.sid("SQL-02"), "sqlEndpoint": "sql02:1433"}],
                    "witnessServerIds": [self.sid("WITNESS-01")]})
        wait("réplica saudável", self.healthy, timeout=600, every=10)
        return g["id"]

    def scenario(self, sid, name, fn):
        log(f"==== {sid}: {name}")
        started = time.time()
        try:
            details = fn() or {}
            passed = details.pop("passed", True)
        except (TimeoutError, AssertionError, ValueError, KeyError, IndexError, StopIteration) as e:
            details, passed = {"erro": str(e)}, False
        details["duracao_s"] = round(time.time() - started)
        self.scenarios.append({"id": sid, "name": name, "passed": passed, "details": details})
        log(f"==== {sid}: {'APROVADO' if passed else 'REPROVADO'} {details}")

    def active_alerts(self, rule=None, roots=None):
        return [a for a in self.admin("GET", "/alerts")
                if (rule is None or a["ruleKey"] == rule) and (roots is None or a["rootName"] in roots)]

    def labdb(self, server):
        return next(d for d in self.admin("GET", f"/databases?serverId={self.sid(server)}") if d["name"] == "LabDb")

    # 1. frequência de log e RPO normal
    def baseline(self):
        lags, end = [], time.time() + int(os.environ.get("LAB_BASELINE_SECONDS", "180"))
        while time.time() < end:
            g = self.group()
            lags.append(g["maxLagSeconds"] if g["maxLagSeconds"] is not None else 10 ** 6)
            time.sleep(5)
        primary = self.group()["primaryServerName"]
        backups = self.admin("GET", f"/databases/{self.labdb(primary)['id']}/backups?take=60")
        logs = [b["startedAt"] for b in backups if b["backupType"] == "TransactionLog" and b["status"] == "Verified"]
        gaps = intervals(logs[:25])
        self.measured["log_backup_p95_seconds"] = percentile(gaps, 95)
        self.measured["rpo_normal_seconds"] = max(lags)
        return {"amostras_atraso": len(lags), "atraso_max_s": max(lags), "atraso_medio_s": round(sum(lags) / len(lags), 1),
                "backups_log": len(logs), "intervalo_p95_s": percentile(gaps, 95), "intervalo_max_s": max(gaps, default=None)}

    # 2. detecção de falha da aplicação
    def detection(self):
        root = f"application/{self.app['id']}"
        open_incident = lambda: next((i for i in self.admin("GET", "/incidents?status=open") if i["rootResource"] == root), None)
        if open_incident():
            raise AssertionError("já existe incidente aberto para a aplicação")
        seconds = 90
        request("POST", f"{WRITER}/fault?seconds={seconds}")
        t0 = time.time()
        inc = wait("incidente da aplicação", open_incident, timeout=120, every=1)
        detected = round(time.time() - t0, 1)
        self.measured["detection_seconds"] = detected
        log(f"INC-{inc['number']:04d} aberto {detected} s após o 503")
        resolved = lambda: self.admin("GET", f"/incidents/{inc['id']}")["status"] == "Resolved"
        wait("incidente encerrado após o fim da falha", resolved, timeout=seconds + 180, every=5)
        recovered = round(time.time() - t0 - seconds, 1)
        return {"incidente": f"INC-{inc['number']:04d}", "deteccao_s": detected, "encerrado_apos_fim_da_falha_s": recovered,
                "passed": detected <= TARGETS["detection_seconds"][1]}

    def writer_ok(self):
        try:
            with OPENER.open(f"{WRITER}/health/ready", timeout=5) as r:
                return r.status == 200
        except (urllib.error.URLError, OSError):
            return False

    # 3. CT005 secundário fora
    def ct005(self):
        host_rules = {"disk.used", "cpu.sustained", "memory.used"}
        before = {(a["ruleKey"], a["resource"]) for a in self.active_alerts()}
        docker("POST", f"/containers/{container('sql02')}/stop")
        t0, writes_ok, checks = time.time(), 0, 0
        try:
            def alert():
                nonlocal writes_ok, checks
                checks += 1
                writes_ok += self.writer_ok()
                found = [a for a in self.active_alerts(roots={"LAB", "SQL-02"})
                         if a["ruleKey"] not in host_rules and (a["ruleKey"], a["resource"]) not in before]
                return found or None
            found = wait("alerta novo do secundário", alert, timeout=300, every=5)
            opened = round(time.time() - t0)
            log(f"alertas: {[(a['ruleKey'], a['level'], a['message']) for a in found]}")
        finally:
            docker("POST", f"/containers/{container('sql02')}/start")
        t1 = time.time()
        keys = {(a["ruleKey"], a["resource"]) for a in found}
        wait("alerta do secundário encerrar", lambda: not keys & {(a["ruleKey"], a["resource"]) for a in self.active_alerts()},
             timeout=600, every=5)
        wait("réplica saudável de novo", self.healthy, timeout=600, every=10)
        return {"alerta_aberto_s": opened, "regras": sorted({a["ruleKey"] for a in found}),
                "gravacoes_no_primario_ok": f"{writes_ok}/{checks}", "recuperado_apos_religar_s": round(time.time() - t1),
                "passed": writes_ok == checks}

    # 4. CT006/CT007 comunicação interrompida
    def ct006(self):
        before = next(r for r in self.group()["replicas"] if r["serverName"] == "SQL-02")["restoredLsn"]
        pause = int(os.environ.get("LAB_PAUSE_SECONDS", "120"))
        docker("POST", f"/containers/{container('agent02')}/pause")
        t0 = time.time()
        try:
            silent = wait("alerta de agente sem comunicação", lambda: self.active_alerts(rule="agent.silence"), timeout=pause + 60, every=5)
            silent_after = round(time.time() - t0)
            log(f"alerta {silent[0]['message']} após {silent_after} s")
            time.sleep(max(0, pause - (time.time() - t0)))
        finally:
            docker("POST", f"/containers/{container('agent02')}/unpause")
        t1, peak = time.time(), 0

        def caught_up():
            nonlocal peak
            g = self.healthy()
            rep = next(r for r in self.group()["replicas"] if r["serverName"] == "SQL-02")
            peak = max(peak, rep["pendingFiles"])
            return g
        wait("pendências processadas", caught_up, timeout=600, every=5)
        after = next(r for r in self.group()["replicas"] if r["serverName"] == "SQL-02")["restoredLsn"]
        return {"pausa_s": pause, "alerta_silencio_s": silent_after, "pendencias_pico": peak,
                "recuperado_apos_retomar_s": round(time.time() - t1), "lsn_antes": before, "lsn_depois": after,
                "passed": after != before}

    # 5. CT018 disco cheio
    def ct018(self):
        """Sobe o nível do alerta de disco para Crítico baixando os limites; o host do laboratório pode já estar em Atenção."""
        levels = lambda: {a["resource"]: a["level"] for a in self.active_alerts(rule="disk.used")}
        before = levels()
        rule = next(r for r in self.admin("GET", "/alert-rules") if r["key"] == "disk.used")
        original = {k: rule[k] for k in ("warning", "critical", "consecutiveSamples", "enabled")}
        self.admin("PUT", "/alert-rules/disk.used", {"warning": 1, "critical": 2, "consecutiveSamples": 1, "enabled": True})
        t0 = time.time()
        try:
            raised = wait("alerta de disco crítico",
                          lambda: [r for r, l in levels().items() if l == "Critical" and before.get(r) != "Critical"], timeout=180, every=5)
            opened = round(time.time() - t0)
        finally:
            self.admin("PUT", "/alert-rules/disk.used", original)
        t1 = time.time()
        wait("alerta de disco voltar ao nível anterior", lambda: all(levels().get(r) == before.get(r) for r in raised), timeout=180, every=5)
        return {"antes": before or "nenhum", "alerta_critico_s": opened, "recursos": len(raised), "normalizado_s": round(time.time() - t1)}

    # 6. CT019 restauração isolada
    def ct019(self):
        primary = self.group()["primaryServerName"]
        db = self.labdb(primary)
        req = self.admin("POST", f"/databases/{db['id']}/restore-tests")
        done = lambda: next((t for t in self.admin("GET", f"/databases/{db['id']}/restore-tests")
                             if t["id"] == req["operationId"] and t["status"] in ("Succeeded", "Failed", "Expired", "Cancelled")), None)
        t = wait("teste de restauração", done, timeout=600, every=5)
        return {"servidor": primary, "status": t["status"], "logs": t["logsApplied"], "checkdb": t["checkDb"], "linhas": t["rows"],
                "ponto": t["recoveryPoint"], "duracao_ms": t["durationMs"], "erro": t["error"], "passed": t["status"] == "Succeeded"}

    def run_operation(self, body=None, rebuild=None):
        op = self.admin("POST", "/failbacks", rebuild) if rebuild else self.admin("POST", "/failovers", body)
        self.approver("POST", f"/failovers/{op['id']}/approve")
        self.admin("POST", f"/failovers/{op['id']}/execute")

        def finished():
            o = self.admin("GET", f"/failovers/{op['id']}")
            if o["status"] == "Blocked":
                raise AssertionError(f"operação bloqueada: {[s for s in o['steps'] if s['status'] == 'Failed']}")
            return o if o["status"] == "Succeeded" else None
        o = wait("operação concluir", finished, timeout=900, every=3)
        log(f"{o['kind']} para {o['targetServerName']}: RPO {o['observedRpoSeconds']} s, RTO {o['observedRtoSeconds']} s")
        return o

    def data_loss(self):
        """Perda real do failover não planejado: linhas que o SQL-01 gravou e não chegaram ao SQL-02 (lido com o SQL-01
        isolado, antes da reconstrução). O RPO observado do BIM só enxerga os logs que ele conhecia."""
        q = ("SET NOCOUNT ON; SELECT COUNT(*), CONVERT(varchar(30), MAX(CriadoEm), 126) FROM LabDb.dbo.Pedidos "
             f"WHERE Servidor = '{self.sql01_name}'")
        old, new = sql("sql01", q).split(), sql("sql02", q).split()
        rows_old, rows_new = int(old[0]), int(new[0])
        last_old, last_new = (datetime.fromisoformat(x[1][:26]) for x in (old, new))
        seconds = round((last_old - last_new).total_seconds(), 1)
        self.measured["rpo_unplanned_seconds"] = seconds
        log(f"perda real no failover: {rows_old - rows_new} linha(s), {seconds} s de gravações")
        return {"linhas_perdidas": rows_old - rows_new, "perda_real_s": seconds}

    # 7. CT004/CT016/CT023 perda do datacenter primário
    def ct004(self):
        primary = self.group()["primaryServerName"]
        assert primary == "SQL-01", f"o primário deveria ser o SQL-01 (é {primary}); rode o failover_e2e.py de volta"
        self.sql01_name = sql("sql01", "SET NOCOUNT ON; SELECT @@SERVERNAME").split()[-1]
        log("parando agent01 e sql01 (perda do datacenter primário)")
        docker("POST", f"/containers/{container('agent01')}/stop")
        docker("POST", f"/containers/{container('sql01')}/stop")
        t0 = time.time()

        def quorum():
            q = self.admin("GET", f"/sync-groups/{self.gid}/quorum")
            return q if q["reached"] else None
        q = wait("quórum", quorum, timeout=240, every=5)
        quorum_s = round(time.time() - t0)
        o = self.run_operation({"groupId": self.gid, "targetServerId": self.sid("SQL-02"), "planned": False,
                                "fencingMethod": "SqlServiceStoppedAndFirewalled",
                                "fencingEvidence": "docker stop sql01 + agent01 (laboratório)", "formerPrimaryShippingPath": "/ship/sql01"})
        self.measured["rto_seconds"] = o["observedRtoSeconds"]
        wait("gravador escrevendo no SQL-02", self.writer_ok, timeout=120, every=5)
        return {"quorum": f"{q['votes']}/{q['required']}", "quorum_s": quorum_s, "rpo_s": o["observedRpoSeconds"],
                "rto_s": o["observedRtoSeconds"], 
                "passed": o["observedRtoSeconds"] is not None and o["observedRtoSeconds"] <= TARGETS["rto_seconds"][1]}

    # 8. CT017 failback
    def ct017(self):
        docker("POST", f"/containers/{container('sql01')}/start")
        docker("POST", f"/containers/{container('agent01')}/start")
        ro = wait("SQL-01 isolado (READ_ONLY)",
                  lambda: sql("sql01", "SET NOCOUNT ON; SELECT is_read_only FROM sys.databases WHERE name='LabDb'") == "1",
                  timeout=240, every=5)
        lost = self.data_loss()
        rebuild = self.run_operation(rebuild={"groupId": self.gid, "serverId": self.sid("SQL-01"), "shippingPath": "/ship/sql01"})
        wait("SQL-01 sincronizado", self.healthy, timeout=900, every=10)
        back = self.run_operation({"groupId": self.gid, "targetServerId": self.sid("SQL-01"), "planned": True,
                                   "formerPrimaryShippingPath": "/ship/sql02"})
        wait("réplica saudável", self.healthy, timeout=900, every=10)
        wait("gravador escrevendo no SQL-01", self.writer_ok, timeout=120, every=5)
        return {**lost, "sql01_read_only_ao_voltar": bool(ro), "reconstrucao_s": rebuild["observedRtoSeconds"],
                "troca_planejada_rpo_s": back["observedRpoSeconds"], "troca_planejada_rto_s": back["observedRtoSeconds"],
                "primario_final": self.group()["primaryServerName"]}

    def run(self, only):
        started = datetime.now(timezone.utc).isoformat(timespec="seconds")
        self.disk_before = {a["resource"] for a in self.active_alerts(rule="disk.used") if a["level"] != "Normal"}
        plan = [("baseline", "BASE", "Frequência de log e RPO normal (3 min)", self.baseline),
                ("detection", "DET", "Detecção de falha da aplicação", self.detection),
                ("ct005", "CT005", "Secundário fora", self.ct005),
                ("ct006", "CT006/CT007", "Comunicação interrompida e retomada", self.ct006),
                ("ct018", "CT018", "Disco cheio", self.ct018),
                ("ct019", "CT019", "Restauração isolada do LabDb", self.ct019),
                ("ct004", "CT004/CT016/CT023", "Perda do datacenter primário (failover com quórum)", self.ct004),
                ("ct017", "CT017", "Failback (reconstrução e volta planejada)", self.ct017)]
        for key, sid, name, fn in plan:
            if not only or key in only:
                self.scenario(sid, name, fn)
        availability = self.admin("GET", f"/applications/{self.app['id']}/availability?days=1")
        report = {"startedAt": started, "finishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                  "measured": self.measured, "availability24h": availability,
                  "targets": [dict(zip(("key", "name", "measured", "target", "passed"), r)) for r in evaluate(self.measured) if r[2] is not None],
                  "scenarios": self.scenarios}
        out = os.environ.get("LAB_REPORT_DIR") or ("/report" if os.path.isdir("/report") else ".")
        with open(os.path.join(out, "dr-report.json"), "w", encoding="utf-8") as f:
            json.dump(report, f, ensure_ascii=False, indent=2)
        md = markdown(report) + f"\nDisponibilidade da aplicação em 24 h (calculada pelo BIM): {availability['percent']} %.\n"
        with open(os.path.join(out, "dr-report.md"), "w", encoding="utf-8") as f:
            f.write(md)
        print(md, flush=True)
        failed = [s["id"] for s in self.scenarios if not s["passed"]] + [r["key"] for r in report["targets"] if not r["passed"]]
        if failed:
            raise SystemExit(f"reprovados: {failed}")
        log("suíte de desastre aprovada")


if __name__ == "__main__":
    Suite().run(set(sys.argv[1:]))
