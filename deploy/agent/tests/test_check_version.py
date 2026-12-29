"""Testes da conferência de versão do agente (SDD §42, D93), num repositório git temporário.

Rodar: python3 -m unittest discover -s deploy/agent/tests
"""
import os, subprocess, sys, tempfile, unittest

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "check_version.py")
CSPROJ = "src/Bonomi.BIM.Agent/Bonomi.BIM.Agent.csproj"


class CheckVersionTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.repo = tmp.name
        self.git("init", "-q", "-b", "main")
        self.write(CSPROJ, self.csproj("1.31.0"))
        self.write("src/Bonomi.BIM.Agent.SqlServer/A.cs", "a")
        self.commit()
        self.git("checkout", "-q", "-b", "pr")

    def git(self, *args):
        subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", *args],
                       cwd=self.repo, check=True, capture_output=True)

    def write(self, path, text):
        full = os.path.join(self.repo, path)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w") as f:
            f.write(text)

    def commit(self):
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "x")

    def csproj(self, version):
        tag = f"<Version>{version}</Version>" if version else ""
        return f"<Project><PropertyGroup>{tag}</PropertyGroup></Project>"

    def check(self):
        self.commit()
        return subprocess.run([sys.executable, SCRIPT, "main"], cwd=self.repo, capture_output=True, text=True)

    def test_mudou_o_agente_sem_subir_a_versao_falha(self):
        self.write("src/Bonomi.BIM.Agent.SqlServer/A.cs", "b")
        r = self.check()
        self.assertEqual(r.returncode, 1, r.stderr)
        self.assertIn("1.31.0", r.stdout)

    def test_mudou_o_agente_e_subiu_a_versao_passa(self):
        self.write("src/Bonomi.BIM.Agent.SqlServer/A.cs", "b")
        self.write(CSPROJ, self.csproj("1.100.0"))  # comparação numérica, não de texto
        self.assertEqual(self.check().returncode, 0)

    def test_versao_menor_falha(self):
        self.write(CSPROJ, self.csproj("1.4.0"))
        self.assertEqual(self.check().returncode, 1)

    def test_mudanca_fora_do_agente_nao_exige_versao(self):
        self.write("src/Bonomi.BIM.Web/x.ts", "x")
        self.assertEqual(self.check().returncode, 0)

    def test_main_avancou_depois_do_inicio_do_pr_nao_conta_como_mudanca_do_pr(self):
        self.write("src/Bonomi.BIM.Web/x.ts", "x")
        self.commit()
        self.git("checkout", "-q", "main")
        self.write("src/Bonomi.BIM.Agent.SqlServer/A.cs", "c")
        self.write(CSPROJ, self.csproj("1.32.0"))
        self.commit()
        self.git("checkout", "-q", "pr")
        self.write("src/Bonomi.BIM.Web/y.ts", "y")
        self.assertEqual(self.check().returncode, 0)

    def test_versao_removida_falha(self):
        self.write(CSPROJ, self.csproj(None))
        self.assertEqual(self.check().returncode, 1)

    def test_base_sem_versao_vale_1_0_0(self):
        self.git("checkout", "-q", "main")
        self.write(CSPROJ, self.csproj(None))
        self.commit()
        self.git("checkout", "-q", "-B", "pr")
        self.write(CSPROJ, self.csproj("1.31.0"))
        self.assertEqual(self.check().returncode, 0)


if __name__ == "__main__":
    unittest.main()
