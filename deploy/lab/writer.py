"""Laboratório BIM: aplicação de teste que grava em LabDb uma linha a cada 5 segundos.

Como uma aplicação real (decisão D8 do SDD), ela escreve no endpoint de escrita que o BIM publica para o grupo:
depois de um failover o BIM troca o endpoint e a aplicação passa a gravar no novo primário.
"""
import json, os, subprocess, time, urllib.request, urllib.error

API = os.environ.get("BIM_API", "http://api:8080")
EMAIL, PASSWORD, SA = os.environ["BIM_ADMIN_EMAIL"], os.environ["BIM_ADMIN_PASSWORD"], os.environ["SA"]
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))
SQLCMD = "/opt/mssql-tools18/bin/sqlcmd"
token, endpoint, checked = None, "sql01:1433", 0.0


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
    if r.returncode != 0:
        print(f"falha ao inserir em {endpoint}: {(r.stdout + r.stderr).strip().splitlines()[-1:] or ''}", flush=True)
    time.sleep(5)
