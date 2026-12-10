"""Laboratório BIM: cadastra SQL-01, SQL-02 e a testemunha, grava os tokens de registro e cria o aprovador.

Idempotente: se /lab/state/<nome>.env já existe, o servidor não é cadastrado de novo.
"""
import json, os, time, urllib.request, urllib.error

API = os.environ.get("BIM_API", "http://api:8080")
EMAIL, PASSWORD = os.environ["BIM_ADMIN_EMAIL"], os.environ["BIM_ADMIN_PASSWORD"]
STATE = "/lab/state"
LAB_ENVIRONMENT = "00000000-0000-0000-0000-00000000001a"
# Proxy de ambiente (Docker Desktop corporativo) não deve interceptar o tráfego interno do lab.
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
SERVERS = [("SQL-01", "172.30.0.11"), ("SQL-02", "172.30.0.12"), ("WITNESS-01", "172.30.0.13")]
# Failover precisa de aprovação por outra pessoa (RF102).
APPROVER = (os.environ.get("BIM_APPROVER_EMAIL", "aprovador@lab.local"), os.environ.get("BIM_APPROVER_PASSWORD", "Lab!Aprova-Senha-2026"))


def call(method, path, body=None, token=None):
    req = urllib.request.Request(
        API + path, method=method,
        data=json.dumps(body).encode() if body is not None else None,
        headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with OPENER.open(req, timeout=15) as r:
            text = r.read()
            if "json" in (r.headers.get("Content-Type") or ""):
                return r.status, json.loads(text)
            return r.status, text.decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()


def wait_api():
    for _ in range(120):
        try:
            if call("GET", "/health/ready")[0] == 200:
                return
        except (urllib.error.URLError, OSError):
            pass  # API ainda subindo
        time.sleep(2)
    raise SystemExit("API não ficou pronta em 4 minutos")


def main():
    os.makedirs(STATE, exist_ok=True)
    pending = [(n, ip) for n, ip in SERVERS if not os.path.exists(f"{STATE}/{n}.env")]
    if not pending and os.path.exists(f"{STATE}/approver.done"):
        print("Laboratório já inicializado.")
        return
    wait_api()
    status, r = call("POST", "/api/v1/auth/login", {"email": EMAIL, "password": PASSWORD})
    if status != 200:
        raise SystemExit(f"login falhou: {status} {r}")
    token = r["accessToken"]
    for name, ip in pending:
        status, r = call("POST", "/api/v1/servers",
                         {"name": name, "privateIp": ip, "environmentId": LAB_ENVIRONMENT}, token)
        if status not in (200, 201):
            raise SystemExit(f"cadastro de {name} falhou: {status} {r}")
        with open(f"{STATE}/{name}.env.tmp", "w") as f:
            f.write(f"export Agent__ServerId={r['server']['id']}\n")
            f.write(f"export Agent__EnrollmentToken={r['enrollmentToken']}\n")
        os.replace(f"{STATE}/{name}.env.tmp", f"{STATE}/{name}.env")
        print(f"{name} cadastrado.")
    if not os.path.exists(f"{STATE}/approver.done"):
        status, r = call("POST", "/api/v1/users", {"email": APPROVER[0], "password": APPROVER[1], "roles": ["Approver"]}, token)
        if status not in (200, 201) and "Duplicate" not in str(r):
            raise SystemExit(f"criação do aprovador falhou: {status} {r}")
        open(f"{STATE}/approver.done", "w").close()
        print(f"Aprovador {APPROVER[0]} pronto.")


main()
