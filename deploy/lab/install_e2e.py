"""Laboratório BIM: instalação do agente num servidor Linux limpo, como numa máquina real (SDD §29.3).

  1. PACOTES   o painel (nginx -> API) lista os pacotes do agente com SHA-256 em /agent/packages;
  2. CADASTRO  um servidor novo é cadastrado pela API e a resposta traz a URL do canal dos agentes;
  3. INSTALA   no container "cleanserver" (Debian sem nada do BIM) roda o comando da tela Servidores:
               curl .../agent/install.sh | sh -s -- --bim ... --grpc ... --server-id ... --token ...;
  4. ONLINE    o agente instalado sobe com o agent.json gravado pelo instalador e o servidor fica Online;
  5. ATUALIZA  reexecutar o instalador sem token mantém a configuração (o token continua no agent.json).
No fim o servidor de teste é removido do BIM e o container cleanserver é parado.

Uso (laboratório no ar):
  docker compose -f deploy/lab/docker-compose.yml --profile install-test up -d --build cleanserver
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
    -v ./deploy/lab:/suite:ro bootstrap python -u /suite/install_e2e.py
"""
import json, os, sys, time, urllib.request

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from dr_suite import Session, ADMIN, container, docker, log, wait  # noqa: E402

LAB_ENVIRONMENT = "00000000-0000-0000-0000-00000000001a"  # o mesmo do bootstrap.py
WEB = os.environ.get("BIM_WEB", "http://web")
NAME = f"APP-INST-{int(time.time()) % 100000:05d}"
admin = Session(ADMIN)


def run(cmd, detach=False):
    """Roda no cleanserver; devolve (código de saída, saída)."""
    exec_id = json.loads(docker("POST", f"/containers/{container('cleanserver')}/exec",
                                {"Cmd": ["sh", "-c", cmd], "AttachStdout": not detach, "AttachStderr": not detach, "Tty": True}))["Id"]
    out = docker("POST", f"/exec/{exec_id}/start", {"Detach": detach, "Tty": True}).decode(errors="replace").strip()
    if detach:
        return 0, ""
    return json.loads(docker("GET", f"/exec/{exec_id}/json"))["ExitCode"], out


def main():
    with urllib.request.urlopen(f"{WEB}/agent/packages", timeout=30) as r:
        packages = json.loads(r.read())
    files = {p["file"]: p for p in packages["packages"]}
    for f in ("bonomi-agent-linux-x64.tar.gz", "bonomi-agent-linux-arm64.tar.gz", "bonomi-agent-win-x64.zip"):
        assert f in files and len(files[f]["sha256"]) == 64, f"pacote {f} ausente: {packages}"
    log(f"1. PACOTES ok: versão {packages['version']}, {', '.join(f'{k} ({v['size'] // 1_000_000} MB)' for k, v in files.items())}")

    reg = admin("POST", "/servers", {"name": NAME, "privateIp": "10.8.0.99", "environmentId": LAB_ENVIRONMENT})
    sid, token, grpc = reg["server"]["id"], reg["enrollmentToken"], reg["agentGatewayUrl"]
    assert grpc == "https://api:8443", f"URL do canal dos agentes: {grpc}"
    log(f"2. CADASTRO ok: {NAME} ({sid}), canal {grpc}")

    try:
        code, out = run(f"curl -fsSL {WEB}/agent/install.sh | sh -s -- --bim {WEB} --grpc {grpc} "
                        f"--server-id {sid} --token '{token}' --no-start")
        assert code == 0, f"instalador falhou ({code}):\n{out}"
        code, mode = run("stat -c %a /etc/bonomi-agent/agent.json")
        assert mode == "600", f"agent.json com permissão {mode}"
        log("3. INSTALA ok: /opt/bonomi-agent + /etc/bonomi-agent/agent.json (0600)")

        run("cd /opt/bonomi-agent && exec ./Bonomi.BIM.Agent > /var/log/bonomi-agent.log 2>&1", detach=True)
        t = time.time()
        wait(f"{NAME} Online", lambda: next((s for s in admin("GET", "/servers?pageSize=200")["items"]
                                             if s["id"] == sid and s["status"] == "Online"), None), timeout=180, every=3)
        log(f"4. ONLINE ok em {time.time() - t:.0f} s")

        run("pkill -f Bonomi.BIM.Agent; sleep 1")  # no servidor real o instalador para o serviço antes de trocar o programa
        code, out = run(f"curl -fsSL {WEB}/agent/install.sh | sh -s -- --bim {WEB} --no-start && grep -c EnrollmentToken /etc/bonomi-agent/agent.json")
        assert code == 0 and out.strip().endswith("1"), f"reexecução perdeu a configuração:\n{out}"
        log("5. ATUALIZA ok: configuração mantida")
    finally:
        run("pkill -f Bonomi.BIM.Agent || true")
        try:
            admin("DELETE", f"/servers/{sid}?reason=teste%20do%20instalador")
        except SystemExit as e:
            log(f"aviso: não removi {NAME}: {e}")
    log("INSTALADOR OK")


if __name__ == "__main__":
    main()
