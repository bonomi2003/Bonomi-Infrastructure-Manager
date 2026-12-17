#!/usr/bin/env python3
"""Painel web dos Androids (SDD §38 D79): lista, cria, liga, desliga e apaga, chamando o bim-android.

Só usa a biblioteca padrão. Escuta em 127.0.0.1; o acesso de fora passa pelo nginx com login (ver README).
A tela do Android abre no ws-scrcpy (link "Abrir tela"), que enxerga os Androids pelo adb conectado aqui.
"""
import argparse, html, os, re, subprocess, time, urllib.parse
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

NOME = re.compile(r"^[a-z0-9][a-z0-9-]{0,19}$")


@dataclass
class Config:
    bim: list = field(default_factory=lambda: ["sudo", "-n", "/usr/local/bin/bim-android"])
    adb: str = "adb"
    espera_segundos: float = 2
    tentativas: int = 60
    tela_url: str = "/tela/"


def esc(s):
    return html.escape(str(s), quote=True)


class Erro(Exception):
    pass


class Androids:
    def __init__(self, cfg):
        self.cfg = cfg

    def _bim(self, *args):
        r = subprocess.run([*self.cfg.bim, *args], capture_output=True, text=True, timeout=120)
        if r.returncode != 0:
            raise Erro((r.stderr or r.stdout).strip() or f"bim-android {args[0]} falhou")
        return r.stdout

    def listar(self):
        linhas = self._bim("listar").splitlines()[1:]
        return [dict(zip(("nome", "porta", "estado"), l.split())) for l in linhas if l.strip()]

    def criar(self, nome):
        self._bim("criar", nome)

    def ligar(self, nome):
        self._bim("ligar", nome)
        for _ in range(self.cfg.tentativas):
            try:
                self._bim("pronto", nome)
                break
            except Erro:
                time.sleep(self.cfg.espera_segundos)
        else:
            raise Erro(f"o Android '{nome}' não terminou de ligar a tempo; tente atualizar a página em 1 minuto")
        porta = self._bim("porta", nome).strip()
        subprocess.run([self.cfg.adb, "connect", f"127.0.0.1:{porta}"], capture_output=True, timeout=30)

    def desligar(self, nome):
        porta = self._bim("porta", nome).strip()
        subprocess.run([self.cfg.adb, "disconnect", f"127.0.0.1:{porta}"], capture_output=True, timeout=30)
        self._bim("desligar", nome)

    def apagar(self, nome):
        self._bim("apagar", nome, "--confirmar")


CSS = """body{font-family:system-ui,sans-serif;max-width:760px;margin:2rem auto;padding:0 1rem;color:#1d2433}
table{width:100%;border-collapse:collapse}td,th{padding:.6rem;border-bottom:1px solid #e3e6ec;text-align:left}
form{display:inline}button{padding:.4rem .8rem;border-radius:6px;border:1px solid #9aa3b5;background:#fff;cursor:pointer}
button.p{background:#1f6feb;color:#fff;border-color:#1f6feb}.on{color:#1a7f37;font-weight:600}.off{color:#6b7280}
.erro{background:#fde8e8;border:1px solid #f5b5b5;padding:.7rem;border-radius:6px}a.b{margin-right:.4rem}
input{padding:.4rem;border:1px solid #9aa3b5;border-radius:6px}small{color:#6b7280}"""


def pagina(itens, tela_url, erro=None):
    linhas = []
    for a in itens:
        n = esc(a["nome"])
        if a.get("estado") == "ligado":
            estado = '<span class="on">ligado</span>'
            acoes = (f'<a class="b" href="{esc(tela_url)}" target="_blank"><button class="p">Abrir tela</button></a>'
                     f'<form method="post" action="/desligar/{n}"><button>Desligar</button></form>')
        else:
            estado = '<span class="off">desligado</span>'
            acoes = (f'<form method="post" action="/ligar/{n}"><button class="p">Ligar</button></form> '
                     f'<form method="post" action="/apagar/{n}" onsubmit="var c=prompt(\'Isso apaga a conta do '
                     f'WhatsApp guardada. Digite o nome para confirmar:\');if(!c)return false;'
                     f'this.confirmar.value=c"><input type="hidden" name="confirmar"><button>Apagar</button></form>')
        linhas.append(f"<tr><td>{n}</td><td>{esc(a.get('porta', ''))}</td><td>{estado}</td><td>{acoes}</td></tr>")
    caixa = f'<p class="erro">{esc(erro)}</p>' if erro else ""
    return f"""<!doctype html><html lang="pt-BR"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><title>Androids WhatsApp</title><style>{CSS}</style></head>
<body><h1>Androids WhatsApp</h1>{caixa}
<table><tr><th>Número</th><th>Porta</th><th>Estado</th><th></th></tr>{''.join(linhas) or '<tr><td colspan=4>Nenhum Android criado.</td></tr>'}</table>
<h2>Novo Android</h2><form method="post" action="/criar"><input name="nome" placeholder="ex.: 3157-9003" required
pattern="[a-z0-9][a-z0-9-]{{0,19}}"> <button class="p">Criar</button></form>
<p><small>Ligar leva até 1 minuto. Ligue um por vez e desligue depois de conectar na Evolution API.
Ligue cada um pelo menos 1 vez por semana para o WhatsApp não desconectar.</small></p></body></html>"""


def criar_servidor(endereco, cfg):
    androids = Androids(cfg)

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            pass

        def _html(self, status, corpo):
            b = corpo.encode()
            self.send_response(status)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(b)))
            self.send_header("X-Frame-Options", "DENY")
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(b)

        def _lista(self, status=200, erro=None):
            try:
                itens = androids.listar()
            except Erro as e:
                itens, erro = [], erro or str(e)
            self._html(status, pagina(itens, cfg.tela_url, erro))

        def do_GET(self):
            if self.path.split("?")[0] != "/":
                return self._html(404, "não encontrado")
            self._lista()

        def do_POST(self):
            origem = self.headers.get("Origin") or ""
            host = self.headers.get("Host") or ""
            if not origem or urllib.parse.urlsplit(origem).netloc != host:
                return self._html(403, "origem recusada")
            tam = int(self.headers.get("Content-Length") or 0)
            dados = urllib.parse.parse_qs(self.rfile.read(min(tam, 4096)).decode())
            partes = urllib.parse.unquote(self.path).strip("/").split("/")
            acao = partes[0]
            nome = partes[1] if len(partes) == 2 else (dados.get("nome", [""])[0].strip())
            if acao not in ("criar", "ligar", "desligar", "apagar") or not NOME.match(nome):
                return self._lista(400, "Nome inválido: use até 20 letras minúsculas, números e -")
            try:
                if acao == "apagar":
                    if dados.get("confirmar", [""])[0].strip() != nome:
                        return self._lista(400, "Para apagar, digite exatamente o nome do Android.")
                    androids.apagar(nome)
                else:
                    getattr(androids, acao)(nome)
            except Erro as e:
                return self._lista(400, str(e))
            self.send_response(303)
            self.send_header("Location", "/")
            self.end_headers()

    return ThreadingHTTPServer(endereco, Handler)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--porta", type=int, default=int(os.environ.get("PAINEL_PORTA", "8090")))
    p.add_argument("--tela-url", default=os.environ.get("PAINEL_TELA_URL", "/tela/"))
    a = p.parse_args()
    srv = criar_servidor(("127.0.0.1", a.porta), Config(tela_url=a.tela_url))
    print(f"Painel em http://127.0.0.1:{a.porta}")
    srv.serve_forever()


if __name__ == "__main__":
    main()
