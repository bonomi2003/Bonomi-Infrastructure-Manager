"""Testes do instalador Windows (SDD §29.3): roda install.ps1 com pwsh no modo -Root (sem serviço, ACL e firewall),
com um pacote .zip falso cujo agente só registra os pares do comando configure. No Linux o script procura
"Bonomi.BIM.Agent" (sem .exe). Pulado quando o pwsh não está instalado. O caminho real (serviço) roda no CI windows.
"""
import hashlib, json, os, shutil, subprocess, tempfile, unittest, zipfile

from test_install_sh import FAKE_AGENT, fake_bim

SCRIPT = os.path.join(os.path.dirname(__file__), "..", "install.ps1")
PWSH = shutil.which("pwsh")


def make_zip(tmp, version="1"):
    path = os.path.join(tmp, f"agent-{version}.zip")
    with zipfile.ZipFile(path, "w") as z:
        z.writestr("Bonomi.BIM.Agent", FAKE_AGENT)
        z.writestr("Bonomi.BIM.Agent.exe", FAKE_AGENT)
        z.writestr("appsettings.json", '{"v":"%s"}' % version)
    return path, hashlib.sha256(open(path, "rb").read()).hexdigest()


class InstallPs1TextTests(unittest.TestCase):
    def test_script_is_ascii_for_windows_powershell_5(self):
        # O Windows PowerShell 5.1 lê .ps1 sem BOM como ANSI: travessão/acentos em UTF-8 viram aspas "inteligentes" e
        # quebram o script. Mantemos o instalador só em ASCII.
        with open(SCRIPT, "rb") as f:
            f.read().decode("ascii")


@unittest.skipUnless(PWSH, "pwsh não instalado")
class InstallPs1Tests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.root = os.path.join(self.tmp, "root")
        self.pkg, self.sha = make_zip(self.tmp)

    def run_install(self, *args, ok=True):
        r = subprocess.run([PWSH, "-NoProfile", "-NonInteractive", "-File", SCRIPT, "-Root", self.root, *args],
                           capture_output=True, text=True)
        if ok:
            self.assertEqual(0, r.returncode, r.stdout + r.stderr)
        return r

    def cfg_path(self):
        return os.path.join(self.root, "ProgramData", "Bonomi", "Agent", "agent.json")

    def install_dir(self):
        return os.path.join(self.root, "Program Files", "Bonomi", "Agent")

    def test_installs_program_and_config(self):
        self.run_install("-Package", self.pkg, "-Sha256", self.sha.upper(), "-Bim", "https://bim.exemplo.com.br/",
                         "-Grpc", "https://10.8.0.10:8443", "-ServerId", "6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11", "-Token", "tok=en",
                         "-SqlConnection", "Server=localhost;User Id=bim_agent;Password=p@ss w;TrustServerCertificate=True",
                         "-BackupDirectory", r"D:\BIM\Backups", "-InboxDirectory", r"D:\BIM\Inbox",
                         "-ShippingRoots", r"D:\BIM,E:\Envio", "-PeerPort", "8444", "-Databases", "FiadoDigital,Outro")
        self.assertTrue(os.path.exists(os.path.join(self.install_dir(), "appsettings.json")))
        cfg = json.load(open(self.cfg_path()))
        self.assertEqual("https://bim.exemplo.com.br/", cfg["Agent:ServerUrl"])
        self.assertEqual("https://10.8.0.10:8443", cfg["Agent:GrpcUrl"])
        self.assertEqual("6a1b6b2e-6f1c-4b9a-9a55-2f1e8f0b7c11", cfg["Agent:ServerId"])
        self.assertEqual("tok=en", cfg["Agent:EnrollmentToken"])
        self.assertEqual("Server=localhost;User Id=bim_agent;Password=p@ss w;TrustServerCertificate=True",
                         cfg["Agent:SqlServer:ConnectionString"])
        self.assertEqual(r"D:\BIM\Backups", cfg["Agent:SqlServer:BackupDirectory"])
        self.assertEqual(r"D:\BIM\Inbox", cfg["Agent:SqlServer:InboxDirectory"])
        self.assertEqual(r"D:\BIM", cfg["Agent:SqlServer:ShippingRoots:0"])
        self.assertEqual(r"E:\Envio", cfg["Agent:SqlServer:ShippingRoots:1"])
        self.assertEqual("8444", cfg["Agent:Peer:Port"])
        self.assertEqual("FiadoDigital", cfg["Agent:SqlServer:Databases:0"])  # backup automático opt-in (SDD §30, D55)
        self.assertEqual("Outro", cfg["Agent:SqlServer:Databases:1"])

    def test_sql_server_profile_configures_everything_in_one_command(self):
        # SDD §30, D59: um comando por servidor SQL. Conexão integrada (LocalSystem), pastas em C:\BIM, envio direto na 8444
        # liberado só para a rede do túnel (a /24 do canal dos agentes) e o script de permissões do SQL.
        self.run_install("-Package", self.pkg, "-Sha256", self.sha, "-Bim", "https://bim.exemplo.com.br",
                         "-Grpc", "https://10.8.0.10:8443", "-ServerId", "s1", "-Token", "t1",
                         "-SqlServer", "-Databases", "FiadoDigital")
        cfg = json.load(open(self.cfg_path()))
        self.assertEqual("Server=localhost;Integrated Security=True;TrustServerCertificate=True",
                         cfg["Agent:SqlServer:ConnectionString"])
        self.assertEqual(r"C:\BIM\Backups", cfg["Agent:SqlServer:BackupDirectory"])
        self.assertEqual(r"C:\BIM\Inbox", cfg["Agent:SqlServer:InboxDirectory"])
        self.assertEqual(r"C:\BIM", cfg["Agent:SqlServer:ShippingRoots:0"])
        self.assertEqual("8444", cfg["Agent:Peer:Port"])
        self.assertEqual("FiadoDigital", cfg["Agent:SqlServer:Databases:0"])
        sql = open(os.path.join(self.root, "ProgramData", "Bonomi", "Agent", "sql-setup.sql")).read()
        # Permissão de backup em todos os bancos de usuário e no model (bancos novos herdam): quem decide o que tem backup
        # automático é o painel (D55), sem voltar ao servidor.
        for expected in ["CREATE LOGIN [NT AUTHORITY\\SYSTEM] FROM WINDOWS", "ALTER SERVER ROLE dbcreator ADD MEMBER [NT AUTHORITY\\SYSTEM]",
                         "GRANT VIEW SERVER STATE TO [NT AUTHORITY\\SYSTEM]", "USE [msdb]", "db_datareader",
                         "database_id > 4", "QUOTENAME(@db)", "N'model'", "db_backupoperator"]:
            self.assertIn(expected, sql)
        self.assertNotIn("sysadmin", sql)
        out = open(os.path.join(self.root, "firewall.txt")).read() if os.path.exists(os.path.join(self.root, "firewall.txt")) else ""
        self.assertEqual("", out)  # no modo -Root não mexe no firewall

    def test_sql_server_profile_keeps_explicit_values_and_named_instance(self):
        self.run_install("-Package", self.pkg, "-Sha256", self.sha, "-SqlServer", "-SqlInstance", "SQL2019",
                         "-DataRoot", r"D:\Dados\BIM", "-PeerPort", "9444")
        cfg = json.load(open(self.cfg_path()))
        self.assertEqual(r"Server=localhost\SQL2019;Integrated Security=True;TrustServerCertificate=True",
                         cfg["Agent:SqlServer:ConnectionString"])
        self.assertEqual(r"D:\Dados\BIM\Backups", cfg["Agent:SqlServer:BackupDirectory"])
        self.assertEqual("9444", cfg["Agent:Peer:Port"])
        self.assertNotIn("Agent:SqlServer:Databases:0", cfg)  # sem lista: só monitora

    def test_wrong_hash_aborts_without_installing(self):
        r = self.run_install("-Package", self.pkg, "-Sha256", "0" * 64, "-Bim", "https://b", ok=False)
        self.assertNotEqual(0, r.returncode)
        self.assertIn("SHA-256", r.stdout + r.stderr)
        self.assertFalse(os.path.exists(self.install_dir()))

    def test_rerun_updates_program_and_keeps_config(self):
        self.run_install("-Package", self.pkg, "-Sha256", self.sha, "-Bim", "https://b", "-Token", "t1")
        pkg2, sha2 = make_zip(self.tmp, "2")
        self.run_install("-Package", pkg2, "-Sha256", sha2, "-SqlConnection", "Server=.")
        self.assertEqual('{"v":"2"}', open(os.path.join(self.install_dir(), "appsettings.json")).read())
        cfg = json.load(open(self.cfg_path()))
        self.assertEqual("t1", cfg["Agent:EnrollmentToken"])
        self.assertEqual("Server=.", cfg["Agent:SqlServer:ConnectionString"])

    def test_old_package_in_the_cdn_cache_does_not_block_the_update(self):
        with fake_bim("bonomi-agent-win-x64.zip", open(self.pkg, "rb").read(), stale=b"pacote antigo") as url:
            self.run_install("-Bim", url)
        self.assertTrue(os.path.exists(self.install_dir()))

    def test_dry_run_changes_nothing(self):
        r = self.run_install("-Package", self.pkg, "-Sha256", self.sha, "-Bim", "https://b", "-DryRun")
        self.assertIn("nada foi alterado", r.stdout)
        self.assertFalse(os.path.exists(self.root))

    def test_requires_sha_with_local_package(self):
        r = self.run_install("-Package", self.pkg, ok=False)
        self.assertNotEqual(0, r.returncode)
        self.assertIn("-Sha256", r.stdout + r.stderr)

    def test_uninstall_removes_program_and_keeps_config(self):
        self.run_install("-Package", self.pkg, "-Sha256", self.sha, "-Bim", "https://b")
        self.run_install("-Uninstall")
        self.assertFalse(os.path.exists(self.install_dir()))
        self.assertTrue(os.path.exists(self.cfg_path()))


if __name__ == "__main__":
    unittest.main()
