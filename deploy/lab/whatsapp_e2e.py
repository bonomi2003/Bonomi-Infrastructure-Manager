"""Laboratório BIM: roteiro automático do sprint 17 (SDD §27.5), alertas por WhatsApp pela Evolution API.

O serviço `hooks` do laboratório também faz o papel da Evolution API (POST /message/sendText/{instância},
cabeçalho apikey conferido contra LAB_EVOLUTION_KEY). O roteiro:

  1. cadastra o canal WhatsApp com uma chave ERRADA: o teste falha com 401 e o erro não mostra a chave;
  2. troca só a chave (sem reenviar a configuração) e testa de novo: chega uma mensagem por destinatário
     (um número e um grupo), com a chave certa e o texto "*[BIM] Teste ...*";
  3. para o SQL Server em que o gravador escreve: o incidente abre e chega o WhatsApp "aberto"; religa e chega o "Resolvido";
  4. desativa o canal no fim (o laboratório volta a avisar só pelo webhook).

Uso (em deploy/lab):
  docker compose run --rm -v /var/run/docker.sock:/var/run/docker.sock -v .:/suite:ro bootstrap python -u /suite/whatsapp_e2e.py
"""
import http.client, json, os, socket, time, urllib.request, urllib.error

API = os.environ.get("BIM_API", "http://api:8080") + "/api/v1"
HOOKS = os.environ.get("LAB_HOOKS", "http://api:9000")
WRITER = os.environ.get("LAB_WRITER", "http://writer:8090")
ADMIN = (os.environ.get("BIM_ADMIN_EMAIL", "admin@lab.local"), os.environ.get("BIM_ADMIN_PASSWORD", "Lab!Admin-Senha-2026"))
PROJECT = os.environ.get("LAB_COMPOSE_PROJECT", "bim-lab")
KEY = os.environ.get("LAB_EVOLUTION_KEY", "lab-evolution-chave")
APP_NAME = "Gravador LabDb"
NUMBER, GROUP = "5511999998888", "120363025555555555@g.us"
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


def whatsapp():
    return [h for h in request("GET", HOOKS + "/received") if h["event"] == "whatsapp"]


def main():
    token = request("POST", API + "/auth/login", {"email": ADMIN[0], "password": ADMIN[1]})["accessToken"]

    def call(method, path, body=None):
        return request(method, API + path, body, token)

    settings = {"baseUrl": "http://localhost:9000", "instance": "bonomi alertas", "to": f"{NUMBER}, {GROUP}"}

    # 1. chave errada
    saved = call("PUT", "/notification-channels/whatsapp", {"enabled": True, "settings": settings, "secret": "chave-errada-123"})
    assert saved["secretConfigured"] and "chave-errada-123" not in json.dumps(saved), "a resposta não pode trazer a chave"
    result = call("POST", "/notification-channels/whatsapp/test")
    assert not result["ok"], "o teste deveria falhar com a chave errada"
    assert "401" in result["error"] and "chave-errada-123" not in result["error"], result["error"]
    log(f"chave errada recusada: {result['error']}")

    # 2. só a chave muda; a configuração fica
    before = len(whatsapp())
    call("PUT", "/notification-channels/whatsapp", {"enabled": True, "settings": settings, "secret": KEY})
    result = call("POST", "/notification-channels/whatsapp/test")
    assert result["ok"], f"teste do WhatsApp falhou: {result['error']}"
    got = wait("mensagens de teste", lambda: (lambda n: n if len(n) >= 2 else None)(whatsapp()[before:]), timeout=30, every=2)
    assert all(h["apikeyValid"] for h in got), "chave inválida na Evolution API"
    assert {h["payload"]["number"] for h in got} == {NUMBER, GROUP}, got
    assert all(h["path"] == "/message/sendText/bonomi%20alertas" for h in got), got[0]["path"]
    assert all(h["payload"]["text"].startswith("*[BIM]") for h in got), got[0]["payload"]["text"]
    log(f"teste entregue a {len(got)} destinatários: {got[0]['payload']['text'].splitlines()[0]}")

    # 3. incidente real
    app = next((a for a in call("GET", "/applications") if a["name"] == APP_NAME), None)
    if not app:
        raise SystemExit(f"aplicação {APP_NAME} não cadastrada: rode o bootstrap")
    wait("aplicação saudável", lambda: call("GET", f"/applications/{app['id']}")["health"] == "Healthy", timeout=240, every=10)
    sql_host = request("GET", WRITER + "/health/dependencies")["LabDb"]["endpoint"].split(":")[0]
    container = f"{PROJECT}-{sql_host}-1"
    root = f"application/{app['id']}"
    before = len(whatsapp())
    log(f"parando {container} (o gravador escreve nele)")
    docker("POST", f"/containers/{container}/stop")
    t_stop = time.time()
    try:
        inc = wait("incidente aberto", lambda: next((i for i in call("GET", "/incidents?status=open") if i["rootResource"] == root), None),
                   timeout=240, every=10)
        log(f"INC-{inc['number']:04d} aberto em {time.time() - t_stop:.0f} s")
        opened = wait("WhatsApp do incidente aberto",
                      lambda: [h for h in whatsapp()[before:] if f"#{inc['number']} em" in h["payload"]["text"]], timeout=90, every=3)
        log(f"WhatsApp 'aberto' chegou {time.time() - t_stop:.0f} s após parar o SQL: {opened[0]['payload']['text'].splitlines()[0]}")
    finally:
        docker("POST", f"/containers/{container}/start")
        log(f"{container} religado")
    t_start = time.time()
    resolved = wait("WhatsApp do incidente resolvido",
                    lambda: [h for h in whatsapp()[before:] if f"#{inc['number']} resolvido" in h["payload"]["text"]], timeout=420, every=5)
    assert {h["payload"]["number"] for h in resolved} == {NUMBER, GROUP}
    log(f"WhatsApp 'Resolvido' chegou {time.time() - t_start:.0f} s após religar: {resolved[0]['payload']['text'].splitlines()[0]}")

    channel = next(c for c in call("GET", "/notification-channels") if c["kind"] == "WhatsApp")
    log(f"canal: último envio={channel.get('lastSentAt')} erro={channel.get('lastError')}")

    # 4. volta ao estado do laboratório
    call("PUT", "/notification-channels/whatsapp", {"enabled": False, "settings": settings})
    log("canal WhatsApp desativado de novo; roteiro do sprint 17 concluído")


main()
