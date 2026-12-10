"""Laboratório BIM: aplicação de teste que grava em LabDb uma linha a cada 5 segundos.

Também publica health checks na porta 8090 (sprint 7, SDD §17.7):
  /health/live          200 enquanto o processo roda;
  /health/ready         200 se a última gravação no LabDb deu certo há menos de 20 s, senão 503;
  /health/dependencies  JSON com o endpoint de escrita atual e o resultado da última gravação.
Sprint 8 (SDD §18.6): POST /fault?seconds=N força 503 no /health/ready por N segundos (mede a detecção de falha).

Como uma aplicação real (decisão D8 do SDD), ela escreve no endpoint de escrita que o BIM publica para o grupo:
depois de um failover o BIM troca o endpoint e a aplicação passa a gravar no novo primário.
"""
import json, os, subprocess, threading, time, urllib.request, urllib.error
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

API = os.environ.get("BIM_API", "http://api:8080")
EMAIL, PASSWORD, SA = os.environ["BIM_ADMIN_EMAIL"], os.environ["BIM_ADMIN_PASSWORD"], os.environ["SA"]
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
SQLCMD = "/opt/mssql-tools18/bin/sqlcmd"
token, endpoint, checked = None, "sql01:1433", 0.0
last_ok, last_error = 0.0, "ainda não gravou"
fault_until = 0.0


class Health(BaseHTTPRequestHandler):
    def do_POST(self):
        global fault_until
        path, _, query = self.path.partition("?")
        if path != "/fault":
            return self.reply(404, {})
        params = dict(p.split("=", 1) for p in query.split("&") if "=" in p)
        seconds = max(0, min(int(params.get("seconds", "60")), 3600))
        fault_until = time.time() + seconds
        print(f"falha simulada: /health/ready responde 503 por {seconds} s", flush=True)
        self.reply(200, {"faultSeconds": seconds})

    def do_GET(self):
        faulted = time.time() < fault_until
        ready = time.time() - last_ok < 20 and not faulted
        if faulted:
            last_error_now = "falha simulada (POST /fault)"
        else:
            last_error_now = last_error
        if self.path == "/health/live":
            code, body = 200, {"status": "Healthy"}
        elif self.path == "/health/ready":
            code, body = (200, {"status": "Healthy"}) if ready else (503, {"status": "Unhealthy", "error": last_error_now})
        elif self.path == "/health/dependencies":
            code, body = 200, {"LabDb": {"endpoint": endpoint, "ready": ready, "lastError": None if ready else last_error_now}}
        else:
            code, body = 404, {}
        self.reply(code, body)

    def reply(self, code, body):
        data = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass  # sem log por checagem


threading.Thread(target=ThreadingHTTPServer(("0.0.0.0", 8090), Health).serve_forever, daemon=True).start()


def api(path, body=None):
    global token
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = "Bearer " + token
    req = urllib.request.Request(API + path, data=json.dumps(body).encode() if body is not None else None, headers=headers,
                                 method="POST" if body is not None else "GET")
    with OPENER.open(req, timeout=10) as r:
        return json.loads(r.read())


def refresh_endpoint():
    """Lê o endpoint de escrita do grupo que contém LabDb (a cada 15 s)."""
    global token, endpoint, checked
    if time.time() - checked < 15:
        return
    checked = time.time()
    try:
        if not token:
            token = api("/api/v1/auth/login", {"email": EMAIL, "password": PASSWORD})["accessToken"]
        for g in api("/api/v1/sync-groups"):
            if "LabDb" in g["databases"] and g.get("writeEndpoint"):
                if g["writeEndpoint"] != endpoint:
                    print(f"endpoint de escrita mudou: {endpoint} -> {g['writeEndpoint']} (geração {g.get('generation')})", flush=True)
                endpoint = g["writeEndpoint"]
    except urllib.error.HTTPError as e:
        if e.code == 401:
            token = None
    except (urllib.error.URLError, OSError, KeyError, ValueError):
        pass  # API fora do ar: continua no último endpoint conhecido


def sql(server, query):
    host, _, port = server.partition(":")
    return subprocess.run([SQLCMD, "-C", "-S", f"{host},{port or 1433}", "-U", "sa", "-P", SA, "-b", "-l", "5", "-Q", query],
                          capture_output=True, text=True)


r = sql(endpoint, "IF DB_ID('LabDb') IS NULL BEGIN CREATE DATABASE LabDb; ALTER DATABASE LabDb SET RECOVERY FULL; "
                  "ALTER DATABASE LabDb SET AUTO_CLOSE OFF; END")
r = sql(endpoint, "USE LabDb; IF OBJECT_ID('dbo.Pedidos') IS NULL CREATE TABLE dbo.Pedidos (Id int IDENTITY PRIMARY KEY, "
                  "CriadoEm datetime2 NOT NULL DEFAULT SYSUTCDATETIME(), Valor decimal(10,2) NOT NULL, Servidor sysname NOT NULL DEFAULT @@SERVERNAME)")
print("LabDb pronto; inserindo uma linha a cada 5 s.", flush=True)
while True:
    refresh_endpoint()
    r = sql(endpoint, "USE LabDb; INSERT dbo.Pedidos (Valor) VALUES (RAND() * 1000)")
    if r.returncode == 0:
        last_ok = time.time()
    else:
        last_error = f"falha ao gravar em {endpoint}"
        print(f"falha ao inserir em {endpoint}: {(r.stdout + r.stderr).strip().splitlines()[-1:] or ''}", flush=True)
    time.sleep(5)
