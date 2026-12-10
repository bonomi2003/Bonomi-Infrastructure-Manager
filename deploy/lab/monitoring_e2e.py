"""Laboratório BIM: roteiro automático do sprint 7 (SDD §17.7), pela API, como um operador faria.

  1. espera a aplicação "Gravador LabDb" ficar Saudável e testa o webhook do laboratório (assinatura conferida);
  2. para o SQL Server em que o gravador escreve: /health/ready cai, abre um incidente da aplicação e o webhook recebe "opened";
  3. assume o incidente e anota; religa o SQL Server: a aplicação volta, o incidente encerra sozinho e o webhook recebe "resolved";
  4. janela de manutenção (estado Manutenção) e auditoria filtrada + CSV.

Uso (na raiz do repositório):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
    -v ./deploy/lab/monitoring_e2e.py:/e2e.py:ro bootstrap python /e2e.py
"""
import http.client, json, os, socket, time, urllib.request, urllib.error
from datetime import datetime, timedelta, timezone

BASE = os.environ.get("BIM_API", "http://api:8080")
API = BASE + "/api/v1"
HOOKS = os.environ.get("LAB_HOOKS", "http://api:9000")
WRITER = os.environ.get("LAB_WRITER", "http://writer:8090")
ADMIN = (os.environ.get("BIM_ADMIN_EMAIL", "admin@lab.local"), os.environ.get("BIM_ADMIN_PASSWORD", "Lab!Admin-Senha-2026"))
PROJECT = os.environ.get("LAB_COMPOSE_PROJECT", "bim-lab")
APP_NAME = "Gravador LabDb"
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
T0 = time.time()


def log(msg):
    print(f"[{time.time() - T0:6.0f}s] {msg}", flush=True)


def request(method, url, body=None, token=None, raw=False):
    req = urllib.request.Request(url, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with OPENER.open(req, timeout=30) as r:
            text = r.read()
            if raw:
                return r.headers.get("Content-Type"), text.decode("utf-8-sig")
            return json.loads(text) if text else None
    except urllib.error.HTTPError as e:
        raise SystemExit(f"{method} {url} -> {e.code}: {e.read().decode()}")


def call(method, path, body=None, token=None, raw=False):
    return request(method, API + path, body, token, raw)


def wait(what, check, timeout=300, every=5):
    end = time.time() + timeout
    while time.time() < end:
        value = check()
        if value:
            return value
        time.sleep(every)
    raise SystemExit(f"tempo esgotado esperando: {what}")


class DockerConnection(http.client.HTTPConnection):
    def __init__(self):
        super().__init__("docker", timeout=120)

    def connect(self):
        self.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self.sock.connect("/var/run/docker.sock")


def docker(method, path):
    c = DockerConnection()
    c.request(method, path)
    r = c.getresponse()
    data = r.read()
    if r.status >= 400:
        raise SystemExit(f"docker {method} {path} -> {r.status}: {data[:300]}")


def hooks(event):
    return [h for h in request("GET", HOOKS + "/received") if h["event"] == event]


def main():
    token = call("POST", "/auth/login", {"email": ADMIN[0], "password": ADMIN[1]})["accessToken"]
    app = next((a for a in call("GET", "/applications", token=token) if a["name"] == APP_NAME), None)
    if not app:
        raise SystemExit(f"aplicação {APP_NAME} não cadastrada: rode o bootstrap da versão do sprint 7")
    root = f"application/{app['id']}"

    def state():
        a = call("GET", f"/applications/{app['id']}", token=token)
        log(f"{a['name']}: {a['health']} " + ", ".join(f"{e['kind']}={e['health']}({e['consecutiveFailures']})" for e in a["endpoints"]))
        return a
    wait("aplicação saudável", lambda: state()["health"] == "Healthy", timeout=180, every=10)

    before = len(hooks("test"))
    result = call("POST", "/notification-channels/webhook/test", token=token)
    if not result["ok"]:
        raise SystemExit(f"teste do webhook falhou: {result['error']}")
    got = wait("webhook de teste", lambda: hooks("test")[before:], timeout=30, every=2)
    assert all(h["signatureValid"] for h in got), "assinatura do webhook inválida"
    log("webhook de teste recebido com assinatura válida")

    sql_host = request("GET", WRITER + "/health/dependencies")["LabDb"]["endpoint"].split(":")[0]
    container = f"{PROJECT}-{sql_host}-1"
    opened_before, resolved_before = len(hooks("opened")), len(hooks("resolved"))
    log(f"parando {container} (o gravador escreve nele)")
    docker("POST", f"/containers/{container}/stop")
    t_stop = time.time()
    try:
        def open_incident():
            state()
            return next((i for i in call("GET", "/incidents?status=open", token=token) if i["rootResource"] == root), None)
        inc = wait("incidente aberto para a aplicação", open_incident, timeout=240, every=10)
        log(f"INC-{inc['number']:04d} aberto em {time.time() - t_stop:.0f} s: {inc['title']} ({inc['severity']})")
        wait("webhook 'opened'", lambda: hooks("opened")[opened_before:], timeout=60, every=3)
        log("webhook 'opened' recebido")
        call("POST", f"/incidents/{inc['id']}/acknowledge", token=token)
        call("POST", f"/incidents/{inc['id']}/notes", {"text": "E2E: SQL Server parado de propósito"}, token)
        log("incidente assumido e anotado")
    finally:
        docker("POST", f"/containers/{container}/start")
        log(f"{container} religado")

    t_start = time.time()
    wait("aplicação saudável de novo", lambda: state()["health"] == "Healthy", timeout=300, every=10)

    def resolved():
        i = call("GET", f"/incidents/{inc['id']}", token=token)
        return i if i["status"] == "Resolved" else None
    final = wait("incidente encerrado sozinho", resolved, timeout=120, every=5)
    log(f"incidente encerrado {'automaticamente' if final['autoResolved'] else 'manualmente'} {time.time() - t_start:.0f} s após religar")
    wait("webhook 'resolved'", lambda: hooks("resolved")[resolved_before:], timeout=60, every=3)
    log("webhook 'resolved' recebido")
    outages = call("GET", f"/applications/{app['id']}/outages", token=token)
    log(f"indisponibilidades registradas: {[(o['kind'], o['durationSeconds']) for o in outages[-3:]]}")
    report = call("GET", f"/incidents/{inc['id']}/report", token=token, raw=True)[1]
    assert "E2E: SQL Server parado de propósito" in report, "nota não aparece no relatório"
    m = call("GET", "/incidents/metrics?days=1", token=token)
    log(f"métricas: {m['total']} incidente(s), MTTA {m['meanTimeToAcknowledgeSeconds']} s, MTTR {m['meanTimeToResolveSeconds']} s")

    now = datetime.now(timezone.utc)
    a = call("POST", f"/applications/{app['id']}/maintenance",
             {"startsAt": now.isoformat(), "endsAt": (now + timedelta(minutes=10)).isoformat(), "reason": "E2E"}, token)
    assert a["health"] == "Maintenance", a["health"]
    call("DELETE", f"/applications/{app['id']}/maintenance/{a['maintenance'][-1]['id']}", token=token)
    log("janela de manutenção aberta e encerrada")

    page = call("GET", "/audit?action=incident.&take=20", token=token)
    actions = {e["action"] for e in page["items"]}
    assert page["chainValid"], "cadeia de auditoria inválida"
    assert any(x.startswith("incident.") for x in actions), actions
    ctype, csv = call("GET", "/audit/export?action=incident.", token=token, raw=True)
    assert ctype.startswith("text/csv") and csv.startswith("sequence,"), ctype
    log(f"auditoria: {sorted(actions)}; CSV com {csv.count(chr(10)) - 1} linha(s)")
    log("roteiro do sprint 7 concluído")


main()
