"""Testes do bim-android (SDD §38): roda o script com docker, modprobe e getconf falsos no PATH.

O docker falso guarda os containers ligados em um arquivo e registra cada chamada em calls.log.
Rodar: python3 -m unittest discover -s deploy/android/tests -v
"""
import os, stat, subprocess, tempfile, unittest

SCRIPT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "bim-android"))

FAKE_DOCKER = r"""#!/bin/sh
echo "docker $*" >> "$FAKE/calls.log"
touch "$FAKE/running"
case "$1" in
  ps) cat "$FAKE/running" ;;
  exec) [ "$3" = getprop ] && echo "${FAKE_BOOT-1}" ;;
  inspect) grep -qx "$4" "$FAKE/running" && echo true || { echo "no such" >&2; exit 1; } ;;
  run) for a in "$@"; do [ "$prev" = "--name" ] && echo "$a" >> "$FAKE/running"; prev="$a"; done; echo id ;;
  stop|rm) n=$(eval echo \${$#}); grep -vx "$n" "$FAKE/running" > "$FAKE/r2"; mv "$FAKE/r2" "$FAKE/running" ;;
esac
exit 0
"""

FAKE_MODPROBE = """#!/bin/sh
echo "modprobe $*" >> "$FAKE/calls.log"
"""

FAKE_GETCONF = """#!/bin/sh
echo "${FAKE_PAGESIZE:-4096}"
"""


class BimAndroidTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        t = self.tmp.name
        self.bin = os.path.join(t, "bin"); os.mkdir(self.bin)
        self.root = os.path.join(t, "root")
        self.etc = os.path.join(t, "etc")
        for name, body in (("docker", FAKE_DOCKER), ("modprobe", FAKE_MODPROBE), ("getconf", FAKE_GETCONF)):
            p = os.path.join(self.bin, name)
            with open(p, "w") as f:
                f.write(body)
            os.chmod(p, os.stat(p).st_mode | stat.S_IEXEC)

    def tearDown(self):
        self.tmp.cleanup()

    def run_cmd(self, *args, **env):
        e = dict(os.environ, PATH=self.bin + os.pathsep + os.environ["PATH"], FAKE=self.tmp.name,
                 ANDROID_ROOT=self.root, ANDROID_ETC=self.etc, ANDROID_SSH="ubuntu@1.2.3.4")
        e.update(env)
        return subprocess.run(["bash", SCRIPT, *args], env=e, capture_output=True, text=True)

    def calls(self):
        p = os.path.join(self.tmp.name, "calls.log")
        if not os.path.exists(p):
            return ""
        with open(p) as f:
            return f.read()

    def ok(self, *args, **env):
        r = self.run_cmd(*args, **env)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return r

    def test_criar_atribui_portas_sem_repetir(self):
        self.ok("criar", "vendas")
        self.ok("criar", "suporte")
        self.assertEqual(open(os.path.join(self.root, "vendas", "porta")).read().strip(), "5555")
        self.assertEqual(open(os.path.join(self.root, "suporte", "porta")).read().strip(), "5556")
        self.assertTrue(os.path.isdir(os.path.join(self.root, "vendas", "data")))

    def test_criar_reaproveita_porta_livre(self):
        self.ok("criar", "a"); self.ok("criar", "b")
        self.ok("apagar", "a", "--confirmar")
        self.ok("criar", "c")
        self.assertEqual(open(os.path.join(self.root, "c", "porta")).read().strip(), "5555")

    def test_criar_recusa_nome_invalido_e_repetido(self):
        for nome in ("Vendas", "a b", "../x", "", "x" * 21):
            self.assertNotEqual(self.run_cmd("criar", nome).returncode, 0, nome)
        self.ok("criar", "vendas")
        self.assertNotEqual(self.run_cmd("criar", "vendas").returncode, 0)

    def test_ligar_publica_adb_so_no_localhost_com_volume_do_numero(self):
        self.ok("criar", "vendas")
        self.ok("ligar", "vendas")
        run = [l for l in self.calls().splitlines() if l.startswith("docker run")][0]
        self.assertIn("--name android-vendas", run)
        self.assertIn("-p 127.0.0.1:5555:5555", run)
        self.assertIn(f"-v {self.root}/vendas/data:/data", run)
        self.assertIn("--privileged", run)
        self.assertIn("--memory 3g", run)
        self.assertIn("redroid/redroid:", run)
        self.assertIn("androidboot.redroid_gpu_mode=guest", run)
        self.assertNotIn("0.0.0.0", run)

    def test_ligar_usa_imagem_configurada_na_pasta(self):
        self.ok("criar", "vendas")
        with open(os.path.join(self.root, "imagem"), "w") as f:
            f.write("redroid/redroid:12.0.0_64only-mindthegapps\n")
        self.ok("ligar", "vendas")
        run = [l for l in self.calls().splitlines() if l.startswith("docker run")][0]
        self.assertIn(" redroid/redroid:12.0.0_64only-mindthegapps ", run)

    def test_ligar_ja_ligado_nao_cria_outro(self):
        self.ok("criar", "vendas"); self.ok("ligar", "vendas")
        r = self.ok("ligar", "vendas")
        self.assertIn("já está ligado", r.stdout)
        self.assertEqual(self.calls().count("docker run"), 1)

    def test_ligar_inexistente_falha(self):
        r = self.run_cmd("ligar", "nada")
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("criar nada", r.stderr)

    def test_ligar_respeita_limite(self):
        for n in ("a", "b", "c"):
            self.ok("criar", n); self.ok("ligar", n)
        self.ok("criar", "d")
        r = self.run_cmd("ligar", "d")
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("desligue", r.stderr)
        self.ok("ligar", "d", ANDROID_MAX="4")

    def test_desligar_remove_container_e_mantem_dados(self):
        self.ok("criar", "vendas"); self.ok("ligar", "vendas")
        marker = os.path.join(self.root, "vendas", "data", "conta")
        open(marker, "w").write("x")
        self.ok("desligar", "vendas")
        self.assertIn("docker stop android-vendas", self.calls())
        self.assertIn("docker rm android-vendas", self.calls())
        self.assertTrue(os.path.exists(marker))

    def test_listar_mostra_estado_e_porta(self):
        self.ok("criar", "vendas"); self.ok("criar", "suporte"); self.ok("ligar", "vendas")
        out = self.ok("listar").stdout
        linhas = {l.split()[0]: l.split() for l in out.splitlines()[1:]}
        self.assertEqual(linhas["vendas"][1:], ["5555", "ligado"])
        self.assertEqual(linhas["suporte"][1:], ["5556", "desligado"])

    def test_apagar_exige_confirmacao(self):
        self.ok("criar", "vendas")
        self.assertNotEqual(self.run_cmd("apagar", "vendas").returncode, 0)
        self.assertTrue(os.path.isdir(os.path.join(self.root, "vendas")))
        self.ok("apagar", "vendas", "--confirmar")
        self.assertFalse(os.path.exists(os.path.join(self.root, "vendas")))

    def test_preparar_recusa_pagina_64k(self):
        r = self.run_cmd("preparar", FAKE_PAGESIZE="65536")
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("4 KB", r.stderr)
        self.assertNotIn("modprobe", self.calls())

    def test_preparar_carrega_binder_e_persiste(self):
        self.ok("preparar")
        self.assertIn('modprobe binder_linux devices=binder,hwbinder,vndbinder', self.calls())
        self.assertIn("binder_linux", open(os.path.join(self.etc, "modules-load.d", "redroid.conf")).read())
        self.assertIn("devices=binder,hwbinder,vndbinder",
                      open(os.path.join(self.etc, "modprobe.d", "redroid.conf")).read())

    def test_acesso_imprime_tunel_e_scrcpy(self):
        self.ok("criar", "a"); self.ok("criar", "vendas")
        out = self.ok("acesso", "vendas").stdout
        self.assertIn("ssh -N -L 5556:127.0.0.1:5556 ubuntu@1.2.3.4", out)
        self.assertIn("adb connect 127.0.0.1:5556", out)
        self.assertIn("scrcpy -s 127.0.0.1:5556", out)

    def test_instalar_apk_copia_e_instala(self):
        self.ok("criar", "vendas"); self.ok("ligar", "vendas")
        apk = os.path.join(self.tmp.name, "WhatsApp.apk"); open(apk, "w").write("apk")
        self.ok("instalar-apk", "vendas", apk)
        c = self.calls()
        self.assertIn(f"docker cp {apk} android-vendas:/data/local/tmp/app.apk", c)
        self.assertIn("docker exec android-vendas pm install -r /data/local/tmp/app.apk", c)

    def test_porta_imprime_so_o_numero(self):
        self.ok("criar", "a"); self.ok("criar", "b")
        self.assertEqual(self.ok("porta", "b").stdout.strip(), "5556")
        self.assertNotEqual(self.run_cmd("porta", "c").returncode, 0)

    def test_pronto_so_quando_o_android_terminou_de_ligar(self):
        self.ok("criar", "a")
        self.assertNotEqual(self.run_cmd("pronto", "a").returncode, 0)  # desligado
        self.ok("ligar", "a")
        self.assertNotEqual(self.run_cmd("pronto", "a", FAKE_BOOT="").returncode, 0)
        self.ok("pronto", "a")
        self.assertIn("docker exec android-a getprop sys.boot_completed", self.calls())

    def test_instalar_apk_desligado_falha(self):
        self.ok("criar", "vendas")
        apk = os.path.join(self.tmp.name, "w.apk"); open(apk, "w").write("apk")
        r = self.run_cmd("instalar-apk", "vendas", apk)
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("ligar vendas", r.stderr)


if __name__ == "__main__":
    unittest.main()
