"""Laboratório BIM: roteiro automático do sprint 18 (SDD §28.5), monitoramento do Acronis Cyber Protect Cloud.

O serviço `hooks` do laboratório faz o papel da API do Acronis (token client_credentials + resource_statuses paginado
de 2 em 2) em http://localhost:9000, com o cliente de API lab-acronis / lab-acronis-segredo. O roteiro:

  1. configura com o secret ERRADO: a sincronização falha com 401 e o erro não mostra o secret;
  2. corrige o secret: 3 máquinas, sql-01/sql-02 ligadas aos servidores SQL-01/SQL-02, NOTEBOOK-LAB sem ligação;
  3. o backup do SQL-01 no Acronis falha e fica 60 h sem sucesso: abre incidente crítico no servidor SQL-01 e o
     webhook recebe "opened" com o alerta do Acronis;
  4. o backup volta: o incidente encerra sozinho e o webhook recebe "resolved";
  5. deixa as máquinas normais (o laboratório continua sincronizando a cada 10 min).

Uso (na raiz do repositório):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v ./deploy/lab:/suite:ro bootstrap python -u /suite/acronis_e2e.py
"""
import json, os, time, urllib.request, urllib.error

API = os.environ.get("BIM_API", "http://api:8080") + "/api/v1"
HOOKS = os.environ.get("LAB_HOOKS", "http://api:9000")
ADMIN = (os.environ.get("BIM_ADMIN_EMAIL", "admin@lab.local"), os.environ.get("BIM_ADMIN_PASSWORD", "Lab!Admin-Senha-2026"))
CLIENT, SECRET = os.environ.get("LAB_ACRONIS_CLIENT", "lab-acronis"), os.environ.get("LAB_ACRONIS_SECRET", "lab-acronis-segredo")
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
T0 = time.time()


def log(msg):
    print(f"[{time.time() - T0:6.0f}s] {msg}", flush=True)


def request(method, url, body=None, token=None):
    req = urllib.request.Request(url, method=method, data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with OPENER.open(req, timeout=60) as r:
            text = r.read()
            return json.loads(text) if text else None
    except urllib.error.HTTPError as e:
        raise SystemExit(f"{method} {url} -> {e.code}: {e.read().decode()}")


def wait(what, check, timeout=300, every=5):
    end = time.time() + timeout
    while time.time() < end:
        value = check()
        if value:
            return value
        time.sleep(every)
    raise SystemExit(f"tempo esgotado esperando: {what}")


def hooks(event):
    return [h for h in request("GET", HOOKS + "/received") if h["event"] == event]


def main():
    token = request("POST", API + "/auth/login", {"email": ADMIN[0], "password": ADMIN[1]})["accessToken"]

    def call(method, path, body=None):
        return request(method, API + path, body, token)

    def acronis_state(change):
        request("POST", HOOKS + "/acronis/state", change)

    config = {"enabled": True, "datacenterUrl": "http://localhost:9000", "clientId": CLIENT, "tenantId": None}
    servers = {s["name"]: s for s in call("GET", "/servers?pageSize=200")["items"]}
    acronis_state({"sql-01.lab.local": {"status": "ok", "hours": 3}, "NOTEBOOK-LAB": {"status": "warning", "hours": 10}})

    # 1. secret errado
    saved = call("PUT", "/integrations/acronis", {**config, "clientSecret": "secret-errado-123"})
    assert saved["secretConfigured"] and "secret-errado-123" not in json.dumps(saved)
    r = call("POST", "/integrations/acronis/sync")
    assert not r["ok"] and "401" in r["error"] and "secret-errado-123" not in r["error"], r
    log(f"secret errado recusado: {r['error']}")

    # 2. secret certo
    call("PUT", "/integrations/acronis", {**config, "clientSecret": SECRET})
    t = call("POST", "/integrations/acronis/test")
    assert t["ok"] and t["machines"] == 3, t
    r = call("POST", "/integrations/acronis/sync")
    assert r["ok"] and r["machines"] == 3, r
    machines = {w["name"]: w for w in call("GET", "/integrations/acronis/workloads")}
    assert machines["sql-01.lab.local"]["serverName"] == "SQL-01", machines["sql-01.lab.local"]
    assert machines["sql-02.lab.local"]["serverName"] == "SQL-02"
    assert machines["NOTEBOOK-LAB"]["serverId"] is None
    log("3 máquinas sincronizadas (2 páginas): " + ", ".join(f"{n} -> {w['serverName'] or 'não ligado'} ({w['status']}, {w['hoursSinceSuccess']:.0f} h)"
                                                     for n, w in sorted(machines.items())))

    # 3. falha do backup do SQL-01 no Acronis. O disco do host do laboratório costuma passar de 75 % e mantém um
    #    incidente aberto no SQL-01 (o incidente agrupa tudo do servidor, RF132): a regra de disco fica desligada
    #    durante o roteiro para o incidente nascer e morrer só pelo Acronis.
    root = f"server/{servers['SQL-01']['id']}"
    disk = next(r for r in call("GET", "/alert-rules") if r["key"] == "disk.used")
    call("PUT", "/alert-rules/disk.used", {"warning": disk["warning"], "critical": disk["critical"],
                                            "consecutiveSamples": disk["consecutiveSamples"], "enabled": False})
    try:
        steps(call, acronis_state, root)
    finally:
        call("PUT", "/alert-rules/disk.used", {"warning": disk["warning"], "critical": disk["critical"],
                                                "consecutiveSamples": disk["consecutiveSamples"], "enabled": disk["enabled"]})
        log("regra de disco restaurada")

    # 5. tudo normal de novo
    acronis_state({"NOTEBOOK-LAB": {"status": "ok", "hours": 2}})
    call("POST", "/integrations/acronis/sync")
    integration = call("GET", "/integrations/acronis")
    log(f"integração: {integration['machines']} máquina(s), última sincronização {integration['lastSyncAt']}, erro={integration['lastError']}")
    log("roteiro do sprint 18 concluído")


def steps(call, acronis_state, root):
    def open_on_root():
        return next((i for i in call("GET", "/incidents?status=open") if i["rootResource"] == root), None)
    wait("SQL-01 sem incidente aberto", lambda: not open_on_root(), timeout=120, every=5)
    opened_before, escalated_before, resolved_before = len(hooks("opened")), len(hooks("escalated")), len(hooks("resolved"))
    acronis_state({"sql-01.lab.local": {"status": "error", "hours": 60}})
    t_fail = time.time()
    call("POST", "/integrations/acronis/sync")

    def acronis_incident():
        for i in call("GET", "/incidents?status=open"):
            if i["rootResource"] == root:
                full = call("GET", f"/incidents/{i['id']}")
                if any(a["ruleKey"].startswith("acronis.") and a["level"] != "Normal" for a in full["alerts"]):
                    return full
        return None
    inc = wait("incidente do Acronis no SQL-01", acronis_incident, timeout=120, every=5)
    alerts = [a for a in inc["alerts"] if a["ruleKey"].startswith("acronis.") and a["level"] != "Normal"]
    log(f"INC-{inc['number']:04d} {inc['severity']} em {time.time() - t_fail:.0f} s: " + "; ".join(f"{a['ruleKey']}={a['level']}: {a['message']}" for a in alerts))
    assert all(a["level"] == "Critical" for a in alerts), alerts
    got = wait("webhook do incidente do SQL-01", lambda: [h for h in hooks("opened")[opened_before:] + hooks("escalated")[escalated_before:]
                                                          if h["payload"]["incident"] == inc["id"]
                                                          and any(a["rule"].startswith("acronis.") and a["level"] != "Normal" for a in h["payload"]["alerts"])], timeout=60, every=3)
    log(f"webhook '{got[0]['event']}' recebido: {got[0]['payload']['title']}")

    # 4. backup volta
    acronis_state({"sql-01.lab.local": {"status": "ok", "hours": 1}})
    t_ok = time.time()
    call("POST", "/integrations/acronis/sync")

    def acronis_cleared():
        i = call("GET", f"/incidents/{inc['id']}")
        return i if all(a["level"] == "Normal" for a in i["alerts"] if a["ruleKey"].startswith("acronis.")) else None
    cleared = wait("alertas do Acronis normalizados", acronis_cleared, timeout=120, every=5)
    log(f"alertas do Acronis normalizados {time.time() - t_ok:.0f} s após o backup voltar")
    others = [a for a in cleared["alerts"] if not a["ruleKey"].startswith("acronis.") and a["level"] != "Normal"]
    if others:
        # O incidente agrupa tudo do servidor (RF132): outro alerta ativo (ex.: disco do host) o mantém aberto.
        log("incidente continua aberto por outros alertas do servidor: " + "; ".join(f"{a['ruleKey']}: {a['message']}" for a in others))
    else:
        def resolved():
            i = call("GET", f"/incidents/{inc['id']}")
            return i if i["status"] == "Resolved" else None
        final = wait("incidente encerrado", resolved, timeout=120, every=5)
        log(f"incidente encerrado {'automaticamente' if final['autoResolved'] else 'manualmente'} {time.time() - t_ok:.0f} s após o backup voltar")
        wait("webhook 'resolved'", lambda: [h for h in hooks("resolved")[resolved_before:] if h["payload"]["incident"] == inc["id"]], timeout=60, every=3)
        log("webhook 'resolved' recebido")


main()
