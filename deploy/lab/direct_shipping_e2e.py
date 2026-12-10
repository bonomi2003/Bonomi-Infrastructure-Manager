"""Laboratório BIM: envio de backups direto entre agentes por mTLS (SDD §23).

  1. com o grupo LAB saudável, configura o endereço do agente de cada membro (agent01:8444, agent02:8444);
  2. troca o SQL-02 para envio direto (sem pasta) e confere que a réplica continua restaurando backups novos;
  3. troca planejada para o SQL-02 sem pasta: o tail-log vai direto e o SQL-01 vira réplica pelo receptor dele;
  4. troca planejada de volta para o SQL-01, também sem pasta.

Uso (na raiz do repositório):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
      -v ./deploy/lab:/suite:ro bootstrap python -u /suite/direct_shipping_e2e.py
"""
import json, sys

sys.path.insert(0, "/suite")
from failover_e2e import ADMIN, APPROVER, call, docker, group, healthy, log, login, run_operation, wait  # noqa: E402

AGENTS = {"SQL-01": "agent01:8444", "SQL-02": "agent02:8444"}
CONTAINERS = {"SQL-01": "bim-lab-agent01-1", "SQL-02": "bim-lab-agent02-1"}


def restored_lsn(token, server):
    reps = [r for r in group(token)["replicas"] if r["serverName"] == server and r["restoredLsn"]]
    return max((int(r["restoredLsn"]) for r in reps), default=0)


def agent_log(container):
    raw = docker("GET", f"/containers/{container}/logs?stdout=1&stderr=1&tail=400")
    return raw.decode(errors="replace")


def main():
    admin, approver = login(ADMIN), login(APPROVER)
    servers = {s["name"]: s for s in call("GET", "/servers?pageSize=200", token=admin)["items"]}
    sid = lambda n: servers[n]["id"]
    g = group(admin)
    if g["primaryServerName"] != "SQL-01":
        raise SystemExit(f"o roteiro começa com o SQL-01 primário; está {g['primaryServerName']}")
    for name, container in CONTAINERS.items():
        if "Recebedor direto de backups" not in agent_log(container):
            raise SystemExit(f"o agente de {name} não abriu o recebedor direto (Agent__Peer__Port)")
    log("os dois agentes abriram o recebedor mTLS na porta 8444")

    call("PUT", f"/sync-groups/{g['id']}/failover-settings",
         {"endpoints": [{"serverId": sid(n), "sqlEndpoint": f"{n.lower().replace('-', '')}:1433", "agentEndpoint": AGENTS[n]} for n in AGENTS],
          "witnessServerIds": [w["serverId"] for w in g.get("witnesses") or []] or [sid("WITNESS-01")]}, admin)
    log("endereços dos agentes configurados")
    wait("réplica saudável", lambda: healthy(admin), timeout=600, every=10)

    member = next(m for m in group(admin)["members"] if m["serverName"] == "SQL-02")
    before = restored_lsn(admin, "SQL-02")
    changed = call("PUT", f"/sync-groups/{g['id']}/members/{member['memberId']}/shipping-path",
                   {"shippingPath": "", "agentEndpoint": AGENTS["SQL-02"]}, admin)
    m2 = next(m for m in changed["members"] if m["serverName"] == "SQL-02")
    assert m2["agentEndpoint"] == AGENTS["SQL-02"] and not m2["shippingPath"], m2
    log(f"SQL-02 recebe direto de {AGENTS['SQL-02']} (sem pasta); LSN restaurado antes: {before}")
    wait("réplica restaurando backups enviados direto",
         lambda: healthy(admin) if restored_lsn(admin, "SQL-02") > before else None, timeout=600, every=10)
    log(f"réplica avançou para o LSN {restored_lsn(admin, 'SQL-02')} pelo envio direto")

    for target, former in (("SQL-02", "SQL-01"), ("SQL-01", "SQL-02")):
        v = call("POST", "/failovers/validate", {"groupId": g["id"], "targetServerId": sid(target), "planned": True}, admin)
        log(f"validação para {target}: permitido={v['allowed']} {v['reasons']}")
        o = run_operation(admin, approver, {"groupId": g["id"], "targetServerId": sid(target), "planned": True,
                                             "formerPrimaryShippingPath": None})
        fence = next(s for s in o["steps"] if s["type"] == "FencePrimary")
        assert o["observedRpoSeconds"] == 0, o
        now = group(admin)
        fm = next(m for m in now["members"] if m["serverName"] == former)
        assert fm["role"] == "Secondary" and fm["agentEndpoint"] == AGENTS[former] and not fm["shippingPath"], fm
        log(f"{former} virou réplica pelo receptor {AGENTS[former]} (tail-log: {fence['detail']})")
        wait("réplica saudável de novo", lambda: healthy(admin), timeout=600, every=10)

    log("envio direto ok: sincronização, troca planejada ida e volta, sem pasta compartilhada")


if __name__ == "__main__":
    main()
