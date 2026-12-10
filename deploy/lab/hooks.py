"""Laboratório BIM: receptor de webhook (sprint 7). Confere a assinatura X-BIM-Signature e guarda as últimas 200 chamadas.

Roda na rede da API (network_mode: service:api): para o BIM a URL é http://localhost:9000/bim, aceita sem HTTPS por ser
local. Outros containers leem o que chegou em http://api:9000/received.
"""
import base64, hashlib, hmac, json, os, threading
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

SECRET = os.environ.get("BIM_WEBHOOK_SECRET", "lab-webhook-segredo").encode()
# Sprint 17 (SDD §27): também faz o papel da Evolution API em /message/sendText/{instância}.
EVOLUTION_KEY = os.environ.get("LAB_EVOLUTION_KEY", "lab-evolution-chave")
received = []

# Sprint 18 (SDD §28): também faz o papel da API do Acronis Cyber Protect Cloud (token + resource_statuses paginado).
# O estado das máquinas muda por POST /acronis/state {"nome": {"status": "error", "hours": 60}}.
ACRONIS_BASIC = "Basic " + base64.b64encode(
    f"{os.environ.get('LAB_ACRONIS_CLIENT', 'lab-acronis')}:{os.environ.get('LAB_ACRONIS_SECRET', 'lab-acronis-segredo')}".encode()).decode()
ACRONIS_TOKEN = "lab-acronis-token"
acronis_lock = threading.Lock()
acronis = {
    "sql-01.lab.local": {"id": "acr-sql01", "status": "ok", "hours": 3},
    "sql-02.lab.local": {"id": "acr-sql02", "status": "ok", "hours": 4},
    "NOTEBOOK-LAB": {"id": "acr-notebook", "status": "warning", "hours": 10},
}


def acronis_item(name, m):
    now = datetime.now(timezone.utc)
    iso = lambda d: d.strftime("%Y-%m-%dT%H:%M:%SZ")
    success = now - timedelta(hours=m["hours"])
    last_run = now - timedelta(hours=min(m["hours"], 1)) if m["status"] in ("error", "critical") else success
    return {
        "context": {"id": m["id"], "name": name, "type": "resource.machine"},
        "aggregate": {"status": m["status"], "names": "Diário BIM lab"},
        "policies": [{"type": "policy.backup.machine", "last_run": iso(last_run), "last_success_run": iso(success),
                      "next_run": iso(success + timedelta(hours=24))}],
    }


class Hooks(BaseHTTPRequestHandler):
    def _send(self, code, body):
        data = json.dumps(body, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        if self.path.startswith("/message/sendText/"):
            valid = hmac.compare_digest(self.headers.get("apikey", ""), EVOLUTION_KEY)
            payload = json.loads(body or b"{}")
            received.append({"path": self.path, "event": "whatsapp", "apikeyValid": valid, "payload": payload})
            del received[:-200]
            print(f"whatsapp para {payload.get('number')} chave {'ok' if valid else 'INVÁLIDA'}: {str(payload.get('text'))[:200]}", flush=True)
            return self._send(201 if valid else 401, {"key": {"id": "lab"}, "status": "PENDING"} if valid else {"error": "Unauthorized"})
        if self.path == "/api/2/idp/token":
            ok = hmac.compare_digest(self.headers.get("Authorization", ""), ACRONIS_BASIC) and b"grant_type=client_credentials" in body
            print(f"acronis token {'ok' if ok else 'RECUSADO'}", flush=True)
            exp = int((datetime.now(timezone.utc) + timedelta(hours=2)).timestamp())
            return self._send(200, {"access_token": ACRONIS_TOKEN, "token_type": "bearer", "expires_on": exp}) if ok \
                else self._send(401, {"error": "invalid_client"})
        if self.path == "/acronis/state":
            with acronis_lock:
                for name, change in json.loads(body or b"{}").items():
                    acronis.setdefault(name, {"id": "acr-" + name.lower(), "status": "ok", "hours": 1}).update(change)
                print(f"acronis estado: {acronis}", flush=True)
                return self._send(200, acronis)
        expected = "sha256=" + hmac.new(SECRET, body, hashlib.sha256).hexdigest()
        valid = hmac.compare_digest(expected, self.headers.get("X-BIM-Signature", ""))
        try:
            payload = json.loads(body)
        except ValueError:
            payload = body.decode(errors="replace")
        item = {"path": self.path, "event": self.headers.get("X-BIM-Event"), "signatureValid": valid, "payload": payload}
        received.append(item)
        del received[:-200]
        print(f"webhook {item['event']} assinatura {'ok' if valid else 'INVÁLIDA'}: {json.dumps(payload, ensure_ascii=False)[:300]}", flush=True)
        self._send(200 if valid else 401, {"ok": valid})

    def do_GET(self):
        url = urlparse(self.path)
        if url.path == "/api/resource_management/v4/resource_statuses":
            if self.headers.get("Authorization") != "Bearer " + ACRONIS_TOKEN:
                return self._send(401, {"error": "unauthorized"})
            with acronis_lock:
                items = [acronis_item(n, m) for n, m in sorted(acronis.items())]
            start = int(parse_qs(url.query).get("after", ["0"])[0])
            page = items[start:start + 2]  # páginas de 2 para exercitar o cursor
            after = str(start + 2) if start + 2 < len(items) else None
            return self._send(200, {"items": page, "paging": {"cursors": {"after": after}}})
        self._send(200, received) if self.path == "/received" else self._send(404, {})

    def log_message(self, *args):
        pass


ThreadingHTTPServer(("0.0.0.0", 9000), Hooks).serve_forever()
