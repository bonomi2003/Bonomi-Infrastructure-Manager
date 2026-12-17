"""Testes do painel web dos Androids (SDD §38 D79): servidor real numa porta livre, bim-android e adb falsos.

Rodar: python3 -m unittest discover -s deploy/android/tests -v
"""
import os, stat, sys, tempfile, threading, unittest, urllib.error, urllib.parse, urllib.request

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "painel"))
import bim_android_web as web  # noqa: E402

FAKE_BIM = r"""#!/bin/sh
echo "bim-android $*" >> "$FAKE/calls.log"
case "$1" in
  listar) printf 'NOME                 PORTA  ESTADO\n3157-9003            5555   ligado\n3157-9006            5556   desligado\n' ;;
  porta) [ "$2" = "3157-9006" ] && echo 5556 || echo 5555 ;;
  criar) [ "$2" = "ruim" ] && { echo "erro: nome inválido: 'ruim'" >&2; exit 1; } ;;
esac
exit 0
"""

FAKE_ADB = """#!/bin/sh
echo "adb $*" >> "$FAKE/calls.log"
"""


class PainelTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        t = self.tmp.name
        os.environ["FAKE"] = t
        paths = {}
        for name, body in (("bim-android", FAKE_BIM), ("adb", FAKE_ADB)):
            p = os.path.join(t, name)
            with open(p, "w") as f:
                f.write(body)
            os.chmod(p, os.stat(p).st_mode | stat.S_IEXEC)
            paths[name] = p
        cfg = web.Config(bim=[paths["bim-android"]], adb=paths["adb"], espera_segundos=0, tela_url="/tela/")
        self.server = web.criar_servidor(("127.0.0.1", 0), cfg)
        self.base = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def tearDown(self):
        self.server.shutdown(); self.server.server_close()
        self.tmp.cleanup()

    def calls(self):
        p = os.path.join(self.tmp.name, "calls.log")
        if not os.path.exists(p):
            return []
        with open(p) as f:
            return f.read().splitlines()

    def get(self, path="/"):
        with urllib.request.urlopen(self.base + path) as r:
            return r.status, r.read().decode()

    def post(self, path, data=None, origin=True):
        req = urllib.request.Request(self.base + path, data=urllib.parse.urlencode(data or {}).encode(), method="POST")
        if origin:
            req.add_header("Origin", self.base)
        opener = urllib.request.build_opener(NoRedirect)
        try:
            with opener.open(req) as r:
                return r.status, r.read().decode()
        except urllib.error.HTTPError as e:
            return e.code, e.read().decode()

    def test_lista_numeros_com_estado_e_botoes(self):
        s, html = self.get()
        self.assertEqual(s, 200)
        self.assertIn("3157-9003", html); self.assertIn("3157-9006", html)
        self.assertIn('action="/desligar/3157-9003"', html)
        self.assertIn('action="/ligar/3157-9006"', html)
        self.assertNotIn('action="/ligar/3157-9003"', html)
        self.assertIn("/tela/", html)

    def test_criar_e_volta_para_a_lista(self):
        s, _ = self.post("/criar", {"nome": "3157-9999"})
        self.assertEqual(s, 303)
        self.assertIn("bim-android criar 3157-9999", self.calls())

    def test_erro_do_bim_android_aparece(self):
        s, html = self.post("/criar", {"nome": "ruim"})
        self.assertEqual(s, 400)
        self.assertIn("nome inválido", html)

    def test_ligar_espera_e_conecta_adb(self):
        s, _ = self.post("/ligar/3157-9006")
        self.assertEqual(s, 303)
        c = self.calls()
        self.assertLess(c.index("bim-android ligar 3157-9006"), c.index("adb connect 127.0.0.1:5556"))
        self.assertIn("bim-android pronto 3157-9006", c)

    def test_desligar_desconecta_adb(self):
        self.post("/desligar/3157-9003")
        c = self.calls()
        self.assertIn("adb disconnect 127.0.0.1:5555", c)
        self.assertIn("bim-android desligar 3157-9003", c)

    def test_apagar_exige_confirmacao_digitada(self):
        s, _ = self.post("/apagar/3157-9006", {"confirmar": "errado"})
        self.assertEqual(s, 400)
        self.assertNotIn("bim-android apagar 3157-9006 --confirmar", self.calls())
        s, _ = self.post("/apagar/3157-9006", {"confirmar": "3157-9006"})
        self.assertEqual(s, 303)
        self.assertIn("bim-android apagar 3157-9006 --confirmar", self.calls())

    def test_post_de_outro_site_e_recusado(self):
        s, _ = self.post("/ligar/3157-9006", origin=False)
        self.assertEqual(s, 403)
        self.assertEqual(self.calls(), [])

    def test_nome_com_caracteres_estranhos_nao_chega_no_shell(self):
        s, _ = self.post("/ligar/x;rm%20-rf")
        self.assertEqual(s, 400)
        self.assertEqual(self.calls(), ["bim-android listar"])

    def test_nao_escapa_html_injetado(self):
        self.assertEqual(web.esc("<b>"), "&lt;b&gt;")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


if __name__ == "__main__":
    unittest.main()
