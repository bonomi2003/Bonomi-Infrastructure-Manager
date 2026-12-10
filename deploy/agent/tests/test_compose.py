"""Testes do docker-compose de produção (SDD §29): sem o perfil https, BIM_DOMAIN e BIM_TLS não podem ser exigidos.

Quem já tem nginx na VPS (caso da produção) não liga o Caddy, e o compose não pode se recusar a subir por causa dele.
Rodar: python3 -m unittest discover -s deploy/agent/tests
"""
import os, shutil, subprocess, unittest

COMPOSE = os.path.join(os.path.dirname(__file__), "..", "..", "docker-compose.yml")
BASE_ENV = {
    "POSTGRES_PASSWORD": "x", "BIM_ADMIN_EMAIL": "a@b.c", "BIM_ADMIN_PASSWORD": "x", "BIM_CA_PASSWORD": "x",
}


def compose_config(extra_env, *args):
    env = {k: v for k, v in os.environ.items() if not k.startswith("BIM_") and k != "POSTGRES_PASSWORD"}
    env.update(BASE_ENV)
    env.update(extra_env)
    return subprocess.run(
        ["docker", "compose", "-f", COMPOSE, "--env-file", os.devnull, *args, "config", "--quiet"],
        env=env, capture_output=True, text=True)


@unittest.skipUnless(shutil.which("docker") and subprocess.run(
    ["docker", "compose", "version"], capture_output=True).returncode == 0, "docker compose ausente")
class ComposeTests(unittest.TestCase):
    def test_sem_perfil_https_nao_exige_variaveis_do_caddy(self):
        r = compose_config({})
        self.assertEqual(r.returncode, 0, r.stderr)

    def test_segredos_continuam_obrigatorios(self):
        r = compose_config({"BIM_CA_PASSWORD": ""})
        self.assertNotEqual(r.returncode, 0)
        self.assertIn("BIM_CA_PASSWORD", r.stderr)

    def test_perfil_https_com_dominio_configura_caddy(self):
        r = compose_config({"BIM_DOMAIN": "bim.exemplo.com", "BIM_TLS": "internal"}, "--profile", "https")
        self.assertEqual(r.returncode, 0, r.stderr)


if __name__ == "__main__":
    unittest.main()
