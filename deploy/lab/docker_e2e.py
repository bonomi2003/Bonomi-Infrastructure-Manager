"""Laboratório BIM: Docker completo (sprint 14, SDD §24), pela API, como um operador faria.

  1. o inventário traz detalhes do inspect (projeto do Compose, portas, redes) e a stack bim-lab aparece;
  2. logs do container writer pedidos ao agente;
  3. volumes e redes do Docker do SQL-01;
  4. edição do writer: 1 CPU, 512 MB e política always, conferida no próprio Docker; volta para unless-stopped;
  5. um container que falha sempre (restart: always) vira "em loop", abre incidente e, removido, o incidente fecha.

Uso (na raiz do repositório):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
      -v ./deploy/lab:/suite:ro bootstrap python -u /suite/docker_e2e.py
"""
import json, os, sys

sys.path.insert(0, "/suite")
from failover_e2e import ADMIN, call, docker, log, login, wait  # noqa: E402

WRITER = os.environ.get("LAB_WRITER_CONTAINER", "bim-lab-writer-1")
CRASH = "bim-lab-crashloop"
CRASH_IMAGE = os.environ.get("LAB_CRASH_IMAGE", "mirror.gcr.io/library/python:3.13-alpine")


def containers(token):
    return call("GET", "/docker/containers", token=token)


def by_name(token, name):
    return next((c for c in containers(token) if c["name"] == name), None)


def finished(token, op_id):
    def check():
        o = call("GET", f"/operations/{op_id}", token=token)
        return o if o["status"] in ("Succeeded", "Failed", "Expired", "Cancelled") else None
    o = wait(f"operação {op_id}", check, timeout=120, every=2)
    if o["status"] != "Succeeded":
        raise SystemExit(f"operação {o['operationType']} terminou {o['status']}: {o['error']}")
    return o


def inspect(name):
    return json.loads(docker("GET", f"/containers/{name}/json"))


def main():
    admin = login(ADMIN)
    writer = wait("detalhes do inspect no inventário", lambda: (w := by_name(admin, "bim-lab-writer-1")) and w.get("composeProject") and w, timeout=120)
    log(f"writer: projeto {writer['composeProject']}/{writer['composeService']}, redes {writer['networks']}, reinício {writer['restartPolicy']}")
    stacks = call("GET", "/docker/stacks", token=admin)
    lab = next(s for s in stacks if s["project"] == writer["composeProject"])
    log(f"stack {lab['project']}: {len(lab['containers'])} containers, estado {lab['state']}")

    op = call("POST", f"/docker/containers/{writer['id']}/logs", {"tail": 50, "sinceMinutes": 60}, admin)
    text = finished(admin, op["operationId"])["result"]
    lines = [l for l in text.splitlines() if l.strip()]
    assert lines, "log vazio"
    log(f"logs do writer: {len(lines)} linhas; última: {lines[-1][:100]}")

    server = writer["serverId"]
    op = call("POST", f"/docker/servers/{server}/resources", None, admin)
    res = json.loads(finished(admin, op["operationId"])["result"])
    used = [v["name"] for v in res["volumes"] if v["usedBy"]]
    log(f"volumes: {len(res['volumes'])} ({len(used)} em uso); redes: {[n['name'] for n in res['networks']]}")
    assert any(writer["name"] in n["containers"] for n in res["networks"]), "writer não aparece em nenhuma rede"

    op = call("PUT", f"/docker/containers/{writer['id']}/settings", {"cpus": 1, "memoryMb": 512, "restartPolicy": "always"}, admin)
    finished(admin, op["operationId"])
    hc = inspect(WRITER)["HostConfig"]
    assert hc["NanoCpus"] == 1_000_000_000 and hc["Memory"] == 512 * 1024 * 1024 and hc["RestartPolicy"]["Name"] == "always", hc
    log("writer editado: 1 CPU, 512 MB, always (conferido no docker inspect)")
    op = call("PUT", f"/docker/containers/{writer['id']}/settings", {"cpus": None, "memoryMb": None, "restartPolicy": "unless-stopped"}, admin)
    finished(admin, op["operationId"])
    log("política do writer de volta para unless-stopped")

    try:
        docker("DELETE", f"/containers/{CRASH}?force=true")
    except SystemExit:
        pass
    docker("POST", f"/containers/create?name={CRASH}", {
        "Image": CRASH_IMAGE, "Cmd": ["sh", "-c", "echo 'crashloop: falhou ao conectar no banco'; exit 1"],
        "HostConfig": {"RestartPolicy": {"Name": "always"}}})
    docker("POST", f"/containers/{CRASH}/start")
    log("container crashloop criado (sai com erro, restart: always)")

    def looping():
        c = by_name(admin, CRASH)
        if c:
            log(f"crashloop: {c['state']}, {c.get('restartsInWindow')} reinícios na janela, em loop={c.get('restartLoop')}")
        return c if c and c.get("restartLoop") else None
    crash = wait("crashloop em loop", looping, timeout=240, every=10)

    def incident():
        items = call("GET", "/incidents?status=open&take=50", token=admin)
        items = items["items"] if isinstance(items, dict) else items
        return next((i for i in items if any("crashloop" in (a.get("message") or "") for a in i.get("alerts", []))
                     or "crashloop" in (i.get("summary") or i.get("message") or "")), None)
    inc = wait("incidente do loop", incident, timeout=180, every=10)
    log(f"incidente aberto: {inc.get('rootName')} ({inc.get('severity')})")

    op = call("POST", f"/docker/containers/{crash['id']}/logs", {"tail": 20, "sinceMinutes": None}, admin)
    assert "falhou ao conectar" in finished(admin, op["operationId"])["result"]
    log("logs do crashloop mostram o erro")

    docker("DELETE", f"/containers/{CRASH}?force=true")
    log("crashloop removido")

    def closed():
        o = call("GET", f"/incidents/{inc['id']}", token=admin)
        alert = next((a for a in o["alerts"] if a["ruleKey"] == "container.restart-loop"), None)
        return o if o["status"] == "Resolved" or (alert and alert["level"] == "Normal") else None
    wait("incidente fechar", closed, timeout=180, every=10)
    log("incidente fechado depois da remoção. Docker completo ok.")


if __name__ == "__main__":
    main()
