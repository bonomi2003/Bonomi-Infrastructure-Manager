"""Laboratório BIM: receptor de webhook (sprint 7). Confere a assinatura X-BIM-Signature e guarda as últimas 200 chamadas.

Roda na rede da API (network_mode: service:api): para o BIM a URL é http://localhost:9000/bim, aceita sem HTTPS por ser
local. Outros containers leem o que chegou em http://api:9000/received.
"""
import hashlib, hmac, json, os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SECRET = os.environ.get("BIM_WEBHOOK_SECRET", "lab-webhook-segredo").encode()
received = []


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
        self._send(200, received) if self.path == "/received" else self._send(404, {})

    def log_message(self, *args):
        pass


ThreadingHTTPServer(("0.0.0.0", 9000), Hooks).serve_forever()
