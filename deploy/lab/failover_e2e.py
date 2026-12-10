"""Laboratório BIM: roteiro automático de failover (SDD §16), pela API, como um operador faria.

  1. cria o grupo LAB (SQL-01 -> SQL-02), configura endpoints e testemunha e espera a réplica ficar saudável;
  2. troca planejada para o SQL-02 (pedido do admin, aprovação do aprovador, execução) e confere que nada se perdeu;
  3. troca planejada de volta para o SQL-01.
Com --unplanned, depois do passo 1: para o SQL-01, espera o quórum, faz failover com fencing declarado, religa o SQL-01
(que fica READ_ONLY, CT013), reconstrói o SQL-01 e volta para ele com troca planejada.

Uso (na raiz do repositório):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v ./deploy/lab/failover_e2e.py:/e2e.py:ro bootstrap python /e2e.py
  (para --unplanned acrescente  -v /var/run/docker.sock:/var/run/docker.sock  : o roteiro para e religa o container do SQL-01)
"""
import http.client, json, os, socket, sys, time, urllib.request, urllib.error

API = os.environ.get("BIM_API", "http://api:8080") + "/api/v1"
ADMIN = (os.environ.get("BIM_ADMIN_EMAIL", "admin@lab.local"), os.environ.get("BIM_ADMIN_PASSWORD", "Lab!Admin-Senha-2026"))
APPROVER = (os.environ.get("BIM_APPROVER_EMAIL", "aprovador@lab.local"), os.environ.get("BIM_APPROVER_PASSWORD", "Lab!Aprova-Senha-2026"))
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
T0 = time.time()
SQL01 = os.environ.get("LAB_SQL01_CONTAINER", "bim-lab-sql01-1")


def log(msg):
    print(f"[{time.time() - T0:6.0f}s] {msg}", flush=True)


def call(method, path, body=None, token=None, ok=(200, 201, 202)):
    req = urllib.request.Request(API + path, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with OPENER.open(req, timeout=30) as r:
            text = r.read()
            return json.loads(text) if text else None
    except urllib.error.HTTPError as e:
        detail = e.read().decode()
        if e.code in ok:
            return json.loads(detail) if detail else None
        raise SystemExit(f"{method} {path} -> {e.code}: {detail}")


def login(cred):
    return call("POST", "/auth/login", {"email": cred[0], "password": cred[1]})["accessToken"]


def wait(what, check, timeout=300, every=5):
    end = time.time() + timeout
    while time.time() < end:
        value = check()
        if value:
            return value
        time.sleep(every)
    raise SystemExit(f"tempo esgotado esperando: {what}")


def group(token):
    return next(g for g in call("GET", "/sync-groups", token=token) if g["name"] == "LAB")


def healthy(token):
    g = group(token)
    reps = [(r["serverName"], r["state"], r["lagSeconds"]) for r in g["replicas"]]
    log(f"grupo {g['state']}, primário {g['primaryServerName']}, réplicas {reps}")
    return g if g["state"] == "Healthy" and all(r[1] == "Healthy" for r in reps) else None


def run_operation(admin, approver, body=None, rebuild=None):
    op = call("POST", "/failbacks", rebuild, admin) if rebuild else call("POST", "/failovers", body, admin)
    log(f"pedido {op['kind']} para {op['targetServerName']} registrado ({op['status']})")
    call("POST", f"/failovers/{op['id']}/approve", None, approver)
    log("aprovado por outra pessoa")
    call("POST", f"/failovers/{op['id']}/execute", None, admin)

    def finished():
        o = call("GET", f"/failovers/{op['id']}", token=admin)
        if o["status"] == "Blocked":
            failed = [s for s in o["steps"] if s["status"] == "Failed"]
            raise SystemExit(f"operação bloqueada: {failed}")
        return o if o["status"] == "Succeeded" else None
    o = wait("operação concluir", finished, timeout=600, every=3)
    for s in o["steps"]:
        log(f"  {s['type']:<24} {s['status']:<10} {s['detail'] or ''}")
    log(f"concluído: RPO {o['observedRpoSeconds']} s, RTO {o['observedRtoSeconds']} s")
    return o


class DockerConnection(http.client.HTTPConnection):
    """Docker Engine API pelo socket montado em /var/run/docker.sock (sem precisar do docker CLI no container)."""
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
    if r.status >= 400:
        raise SystemExit(f"docker {method} {path} -> {r.status}: {data[:300]}")
    return data


def sql(container, query):
    cmd = ["/opt/mssql-tools18/bin/sqlcmd", "-C", "-S", "localhost", "-U", "sa", "-P",
           os.environ.get("LAB_SA_PASSWORD", "Lab!Sql-Senha-2026"), "-h", "-1", "-W", "-Q", query]
    exec_id = json.loads(docker("POST", f"/containers/{container}/exec", {"Cmd": cmd, "AttachStdout": True, "Tty": True}))["Id"]
    return docker("POST", f"/exec/{exec_id}/start", {"Detach": False, "Tty": True}).decode(errors="replace").strip()


def main():
    admin, approver = login(ADMIN), login(APPROVER)
    servers = {s["name"]: s for s in call("GET", "/servers?pageSize=200", token=admin)["items"]}
    sid = lambda n: servers[n]["id"]
    if not any(g["name"] == "LAB" for g in call("GET", "/sync-groups", token=admin)):
        call("POST", "/sync-groups", {"name": "LAB", "primaryServerId": sid("SQL-01"), "databases": ["LabDb"],
                                      "secondaries": [{"serverId": sid("SQL-02"), "shippingPath": "/ship/sql02"}],
                                      "synchronizationIntervalSeconds": 10}, admin)
        log("grupo LAB criado")
    g = group(admin)
    call("PUT", f"/sync-groups/{g['id']}/failover-settings",
         {"endpoints": [{"serverId": sid("SQL-01"), "sqlEndpoint": "sql01:1433"}, {"serverId": sid("SQL-02"), "sqlEndpoint": "sql02:1433"}],
          "witnessServerIds": [sid("WITNESS-01")]}, admin)
    log("endpoints e testemunha configurados")
    wait("réplica saudável", lambda: healthy(admin), timeout=600, every=10)

    if "--unplanned" in sys.argv:
        unplanned(admin, approver, g["id"], sid)
    else:
        planned(admin, approver, g["id"], sid)


def planned(admin, approver, gid, sid):
    for target, former_inbox in (("SQL-02", "/ship/sql01"), ("SQL-01", "/ship/sql02")):
        v = call("POST", "/failovers/validate", {"groupId": gid, "targetServerId": sid(target), "planned": True}, admin)
        log(f"validação para {target}: permitido={v['allowed']} {v['reasons']}")
        run_operation(admin, approver, {"groupId": gid, "targetServerId": sid(target), "planned": True,
                                         "formerPrimaryShippingPath": former_inbox})
        wait("réplica saudável de novo", lambda: healthy(admin), timeout=600, every=10)
    log("troca planejada ida e volta concluída")


def unplanned(admin, approver, gid, sid):
    log("parando o SQL-01 (queda do primário)")
    docker("POST", f"/containers/{SQL01}/stop")

    def quorum():
        q = call("GET", f"/sync-groups/{gid}/quorum", token=admin)
        log(f"quórum {q['votes']}/{q['required']} " + ", ".join(f"{v['name']}={v['primaryUnavailable']}" for v in q["voters"]))
        return q if q["reached"] else None
    wait("quórum", quorum, timeout=180, every=10)
    run_operation(admin, approver, {"groupId": gid, "targetServerId": sid("SQL-02"), "planned": False,
                                    "fencingMethod": "SqlServiceStoppedAndFirewalled",
                                    "fencingEvidence": f"docker stop {SQL01} (laboratório)", "formerPrimaryShippingPath": "/ship/sql01"})
    log("religando o SQL-01: o agente deve colocá-lo em READ_ONLY (CT013)")
    docker("POST", f"/containers/{SQL01}/start")
    wait("SQL-01 READ_ONLY", lambda: sql(SQL01, "SET NOCOUNT ON; SELECT is_read_only FROM sys.databases WHERE name='LabDb'") == "1",
         timeout=180, every=5)
    log("SQL-01 isolado (LabDb READ_ONLY)")
    run_operation(admin, approver, rebuild={"groupId": gid, "serverId": sid("SQL-01"), "shippingPath": "/ship/sql01"})
    wait("SQL-01 sincronizado", lambda: healthy(admin), timeout=600, every=10)
    planned_back = {"groupId": gid, "targetServerId": sid("SQL-01"), "planned": True, "formerPrimaryShippingPath": "/ship/sql02"}
    run_operation(admin, approver, planned_back)
    wait("réplica saudável", lambda: healthy(admin), timeout=600, every=10)
    log("failover não planejado, reconstrução e volta concluídos")


if __name__ == "__main__":
    main()
