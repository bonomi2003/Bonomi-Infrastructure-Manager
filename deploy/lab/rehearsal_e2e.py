"""Laboratório BIM: sprint 16 (SDD §26.5) pela API.

  1. ENSAIO-OK       com a réplica saudável, o ensaio de troca planejada para o SQL-02 fica pronto e não muda nada no grupo;
  2. ENSAIO-BLOQUEIO com o agent02 parado, o ensaio bloqueia (agente do alvo fora) e o grupo continua igual; o agent02 volta;
  3. FAILOVER        ensaio de failover não planejado com o primário no ar: pronto, com atenção no isolamento;
  4. CHECKPOINT      assina o topo da auditoria, verifica e confere o arquivo checkpoints.jsonl dentro do container da API;
  5. RETENCAO        a retenção dos health checks em uso aparece na API.

Uso (laboratório no ar, bootstrap feito):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
    -v ./deploy/lab:/suite:ro bootstrap python -u /suite/rehearsal_e2e.py
"""
import json, os, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import dr_suite as dr  # noqa: E402
from dr_suite import container, docker, log, wait  # noqa: E402

suite = dr.Suite()
admin, gid = suite.admin, suite.gid
sql02 = suite.sid("SQL-02")


def rehearse(planned=True, steps=False):
    r = admin("POST", "/failovers/rehearsals", {"groupId": gid, "targetServerId": sql02, "planned": planned})
    log(f"ensaio {'troca planejada' if planned else 'failover'}: {'PRONTO' if r['ready'] else 'BLOQUEADO'} {r['blockers']}, "
        f"RTO estimado {r['estimatedRtoSeconds']} s ({r['rtoBasis']}), perda {r['estimatedLossSeconds']}")
    for s in r["steps"] if steps or not r["ready"] else []:
        log(f"    {s['status']:<8} {s['title']}: {s['explanation'][:110]}")
    return r


def snapshot():
    g = suite.group()
    ops = admin("GET", f"/failovers?groupId={gid}&take=50")
    return g["generation"], g["primaryServerName"], len(ops)


wait("réplica saudável", suite.healthy, timeout=600, every=10)
before = snapshot()

# 1. ENSAIO-OK
r = rehearse(True, steps=True)
assert r["ready"] and len(r["steps"]) == 7, r
assert snapshot() == before, (snapshot(), before)
log(f"ENSAIO-OK: pronto; geração, primário e operações iguais {before}")

# 2. ENSAIO-BLOQUEIO
docker("POST", f"/containers/{container('agent02')}/stop?t=5")
t = time.time()
r = wait("ensaio bloquear com o agent02 parado",
         lambda: (x := rehearse(True)) and not x["ready"] and "TargetAgentOffline" in x["blockers"] and x, timeout=300, every=15)
log(f"ENSAIO-BLOQUEIO: bloqueado {round(time.time() - t)} s depois de parar o agent02: {r['steps'][0]['explanation']}")
assert snapshot() == before
docker("POST", f"/containers/{container('agent02')}/start")
# O grupo pode continuar "saudável" pelo último relatório; o que vale é o agente voltar a mandar heartbeat.
wait("ensaio pronto de novo", lambda: rehearse(True)["ready"], timeout=300, every=10)
log("ENSAIO-BLOQUEIO: agent02 de volta, ensaio pronto de novo")

# 3. FAILOVER
r = rehearse(False, steps=True)
fence = next(s for s in r["steps"] if s["type"] == "FencePrimary")
assert r["ready"] and fence["status"] == "Warning", r
assert snapshot() == before
history = admin("GET", f"/failovers/rehearsals?groupId={gid}")
log(f"FAILOVER: pronto com atenção no isolamento; {len(history)} ensaios no histórico; nada mudou no grupo")

# 4. CHECKPOINT
cp = admin("POST", "/audit/checkpoints")
v = admin("GET", "/audit/verify")
assert v["chainValid"] and v["checkpointsValid"] and v["lastCheckpoint"]["sequence"] == cp["sequence"], v
exec_id = json.loads(docker("POST", f"/containers/{container('api')}/exec",
                            {"Cmd": ["sh", "-c", "wc -l < /var/lib/bim/keys/audit/checkpoints.jsonl; stat -c %a /var/lib/bim/keys/audit/audit-checkpoint-key.pem"],
                             "AttachStdout": True, "Tty": True}))["Id"]
out = docker("POST", f"/exec/{exec_id}/start", {"Detach": False, "Tty": True}).decode().split()
assert int(out[0]) >= 1 and out[1] == "600", out
log(f"CHECKPOINT: sequência {cp['sequence']} assinada (chave {v['keyId']}); {v['entries']} registros e {v['checkpoints']} checkpoint(s) conferidos;"
    f" arquivo com {out[0]} linha(s), chave com permissão {out[1]}")
audit = admin("GET", "/audit?take=20&action=failover.rehearsal")
assert audit["chainValid"] and audit["items"], audit
log(f"CHECKPOINT: listagem da auditoria íntegra; {len(audit['items'])} ensaios auditados")

# 5. RETENCAO
s = admin("GET", "/applications/settings")
log(f"RETENCAO: health checks guardados por {s['healthCheckRetentionDays']} dias")
log("rehearsal_e2e: todos os cenários passaram")
