"""Testes do instalador Linux (SDD §29.3): roda install.sh num root falso, com um pacote falso.

O pacote falso traz um "Bonomi.BIM.Agent" que só registra os argumentos do comando configure (a gravação do
agent.json em si é testada em C#, AgentConfigWriterTests). Rodar: python3 -m unittest discover -s deploy/agent/tests
"""
import contextlib, hashlib, http.server, io, json, os, platform, subprocess, tarfile, tempfile, threading, unittest

SCRIPT = os.path.join(os.path.dirname(__file__), "..", "install.sh")
FAKE_AGENT = """#!/bin/sh
# agente falso: "configure --config P k=v..." grava os pares num JSON simples
[ "$1" = configure ] || exit 3
shift; [ "$1" = --config ] || exit 4
cfg="$2"; shift 2
mkdir -p "$(dirname "$cfg")"
[ -f "$cfg" ] || echo "{}" > "$cfg"
python3 - "$cfg" "$@" <<'PY'
import json, sys
path, pairs = sys.argv[1], sys.argv[2:]
data = json.load(open(path))
for p in pairs:
    k, v = p.split("=", 1)
    data[k] = v
json.dump(data, open(path, "w"))
PY
"""


LINUX_PACKAGE = "bonomi-agent-%s.tar.gz" % ("linux-x64" if platform.machine() == "x86_64" else "linux-arm64")


@contextlib.contextmanager
def fake_bim(name, data, stale=None):
    """BIM falso com a lista e o pacote. Com stale, imita a CDN que guardou o pacote antigo na URL sem o SHA-256 (SDD §42)."""
    sha = hashlib.sha256(data).hexdigest()
    listing = json.dumps({"version": "1", "packages": [
        {"file": "outro.zip", "runtime": "outro", "size": 1, "sha256": "ab" * 32},
        {"file": name, "runtime": "x", "size": len(data), "sha256": sha}]}).encode()
    pages = {"/agent/packages": listing, f"/agent/packages/{name}": data if stale is None else stale,
             f"/agent/packages/{name}?sha256={sha}": data}

    class H(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            payload = pages.get(self.path)
            self.send_response(200 if payload else 404)
            self.send_header("Content-Type", "application/json" if self.path == "/agent/packages" else "application/octet-stream")
            self.end_headers()
            if payload:
                self.wfile.write(payload)

        def log_message(self, *a):
            pass

    srv = http.server.HTTPServer(("127.0.0.1", 0), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    try:
        yield f"http://127.0.0.1:{srv.server_port}"
    finally:
        srv.shutdown()
        srv.server_close()


def make_package(tmp, version="1"):
    path = os.path.join(tmp, f"bonomi-agent-{version}.tar.gz")
    with tarfile.open(path, "w:gz") as tar:
        for name, content, mode in [("Bonomi.BIM.Agent", FAKE_AGENT, 0o755), ("appsettings.json", '{"v":"%s"}' % version, 0o644)]:
            data = content.encode()
            info = tarfile.TarInfo(name); info.size = len(data); info.mode = mode
            tar.addfile(info, io.BytesIO(data))
    return path, hashlib.sha256(open(path, "rb").read()).hexdigest()


class InstallShTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.root = os.path.join(self.tmp, "root")
        self.pkg, self.sha = make_package(self.tmp)

    def run_install(self, *args, ok=True):
        r = subprocess.run(["sh", SCRIPT, "--root", self.root, "--no-start", *args], capture_output=True, text=True)
        if ok:
            self.assertEqual(0, r.returncode, r.stdout + r.stderr)
        return r

    def config(self):
        return json.load(open(os.path.join(self.root, "etc/bonomi-agent/agent.json")))

    def test_installs_binary_config_and_systemd_unit(self):
        self.run_install("--package", self.pkg, "--sha256", self.sha, "--bim", "https://bim.exemplo.com.br/",
                         "--grpc", "https://10.8.0.10:8443", "--server-id", "6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11", "--token", "tok=en",
                         "--sql-connection", "Server=.;User Id=bim;Password=p@ss w;", "--shipping-root", "/srv/bim a", "--shipping-root", "/srv/b",
                         "--peer-port", "8444", "--database", "FiadoDigital", "--database", "Outro")
        self.assertTrue(os.access(os.path.join(self.root, "opt/bonomi-agent/Bonomi.BIM.Agent"), os.X_OK))
        cfg = self.config()
        self.assertEqual("https://bim.exemplo.com.br/", cfg["Agent:ServerUrl"])  # sem barra dupla
        self.assertEqual("https://10.8.0.10:8443", cfg["Agent:GrpcUrl"])
        self.assertEqual("tok=en", cfg["Agent:EnrollmentToken"])
        self.assertEqual("Server=.;User Id=bim;Password=p@ss w;", cfg["Agent:SqlServer:ConnectionString"])
        self.assertEqual("/srv/bim a", cfg["Agent:SqlServer:ShippingRoots:0"])
        self.assertEqual("/srv/b", cfg["Agent:SqlServer:ShippingRoots:1"])
        self.assertEqual("8444", cfg["Agent:Peer:Port"])
        self.assertEqual("FiadoDigital", cfg["Agent:SqlServer:Databases:0"])  # backup automático opt-in (SDD §30, D55)
        self.assertEqual("Outro", cfg["Agent:SqlServer:Databases:1"])
        self.assertEqual(0o600, os.stat(os.path.join(self.root, "etc/bonomi-agent/agent.json")).st_mode & 0o777)
        self.assertEqual(0o700, os.stat(os.path.join(self.root, "var/lib/bonomi-agent")).st_mode & 0o777)
        unit = open(os.path.join(self.root, "etc/systemd/system/bonomi-agent.service")).read()
        for line in ["Type=notify", "ExecStart=/opt/bonomi-agent/Bonomi.BIM.Agent", "Restart=always", "NoNewPrivileges=true",
                     "ProtectSystem=full", "DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/bonomi-agent/.net", "WantedBy=multi-user.target"]:
            self.assertIn(line, unit)

    def test_wrong_hash_aborts_without_installing(self):
        r = self.run_install("--package", self.pkg, "--sha256", "0" * 64, "--bim", "https://b", ok=False)
        self.assertNotEqual(0, r.returncode)
        self.assertIn("SHA-256", r.stderr)
        self.assertFalse(os.path.exists(os.path.join(self.root, "opt/bonomi-agent")))

    def test_rerun_updates_binary_and_keeps_config(self):
        self.run_install("--package", self.pkg, "--sha256", self.sha, "--bim", "https://a", "--sql-connection", "Server=x", "--token", "t1")
        pkg2, sha2 = make_package(self.tmp, "2")
        self.run_install("--package", pkg2, "--sha256", sha2, "--bim", "https://b")
        cfg = self.config()
        self.assertEqual("https://b/", cfg["Agent:ServerUrl"])
        self.assertEqual("Server=x", cfg["Agent:SqlServer:ConnectionString"])
        self.assertEqual("t1", cfg["Agent:EnrollmentToken"])
        self.assertIn('"v":"2"', open(os.path.join(self.root, "opt/bonomi-agent/appsettings.json")).read())

    def test_dry_run_changes_nothing(self):
        r = self.run_install("--package", self.pkg, "--sha256", self.sha, "--bim", "https://a", "--dry-run")
        self.assertIn("nada foi alterado", r.stdout)
        self.assertFalse(os.path.exists(self.root))

    def test_package_requires_hash_and_unknown_option_fails(self):
        self.assertIn("--sha256", self.run_install("--package", self.pkg, ok=False).stderr)
        self.assertIn("desconhecida", self.run_install("--xyz", ok=False).stderr)

    def test_uninstall_keeps_config(self):
        self.run_install("--package", self.pkg, "--sha256", self.sha, "--bim", "https://a")
        self.run_install("--uninstall")
        self.assertFalse(os.path.exists(os.path.join(self.root, "opt/bonomi-agent")))
        self.assertFalse(os.path.exists(os.path.join(self.root, "etc/systemd/system/bonomi-agent.service")))
        self.assertTrue(os.path.exists(os.path.join(self.root, "etc/bonomi-agent/agent.json")))

    @unittest.skipUnless(platform.machine() in ("x86_64", "aarch64"), "arquitetura sem pacote")
    def test_downloads_list_and_package_from_the_bim(self):
        with fake_bim(LINUX_PACKAGE, open(self.pkg, "rb").read()) as url:
            self.run_install("--bim", url + "/", "--token", "t")
            self.assertEqual(url + "/", self.config()["Agent:ServerUrl"])

    @unittest.skipUnless(platform.machine() in ("x86_64", "aarch64"), "arquitetura sem pacote")
    def test_old_package_in_the_cdn_cache_does_not_block_the_update(self):
        with fake_bim(LINUX_PACKAGE, open(self.pkg, "rb").read(), stale=b"pacote antigo") as url:
            self.run_install("--bim", url)


if __name__ == "__main__":
    unittest.main()
