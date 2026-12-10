"""Laboratório BIM: failover automático do sprint 12 (SDD §22.7), pela API e pelo Docker, sem ninguém aprovar.

Cenários, em sequência:
  AUTO-BLIP  queda curta do SQL-01 (menor que o tempo de detecção): nada de failover, primário volta a READ_WRITE;
  AUTO-LOSS  perda do datacenter primário (para SQL-01 e o agente dele): o BIM promove o SQL-02 sozinho,
             mede o tempo até a operação e até o gravador escrever de novo; o grupo volta a manual; failback;
  AUTO-NET   primário isolado da rede (SQL-01 e agent01 continuam ligados): o agente se isola sozinho (READ_ONLY)
             depois do arrendamento, o BIM promove o SQL-02 e, ao voltar a rede, o SQL-01 continua isolado; failback.

Reaproveita a suíte de desastre (dr_suite.py) para sessão, Docker, SQL e failback.
Uso (laboratório no ar, bootstrap do sprint 7 feito, primário no SQL-01):
  docker compose -f deploy/lab/docker-compose.yml run --rm -v /var/run/docker.sock:/var/run/docker.sock \\
    -v ./deploy/lab:/suite:ro bootstrap python -u /suite/auto_failover_e2e.py [blip] [loss] [net]
"""
import json, os, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import dr_suite as dr  # noqa: E402
from dr_suite import container, docker, log, sql, wait  # noqa: E402

DETECTION = int(os.environ.get("LAB_AUTO_DETECTION_SECONDS", "60"))
NETWORK = os.environ.get("LAB_NETWORK", f"{dr.PROJECT}_default")
# Durante o isolamento o SQL-01 e o agente dele ficam numa rede só deles: num servidor real o agente fala com o SQL local.
ISLAND = f"{dr.PROJECT}_ilha"
READ_ONLY = "SET NOCOUNT ON; SELECT is_read_only FROM sys.databases WHERE name='LabDb'"


class AutoSuite(dr.Suite):
    def automatic(self, enabled=True):
        body = {"enabled": enabled, "detectionSeconds": DETECTION, "maxDataLossSeconds": 300, "cooldownMinutes": 10,
                "preferredTargetServerId": self.sid("SQL-02") if enabled else None}
        a = self.approver_admin("PUT", f"/sync-groups/{self.gid}/automatic-failover", body)
        log(f"automático {'ligado' if enabled else 'desligado'}: {a['state']} {a['reasons']}")
        return a

    def approver_admin(self, method, path, body=None):
        # O administrador do laboratório tem sync.manage e failover.approve.
        return self.admin(method, path, body)

    def state(self):
        return self.admin("GET", f"/sync-groups/{self.gid}/automatic-failover")

    def automatic_ops(self):
        return [o for o in self.admin("GET", f"/failovers?groupId={self.gid}&take=20") if o.get("isAutomatic")]

    def wait_monitoring(self, timeout=180):
        def ok():
            a = self.state()
            return a if a["state"] == "Monitoring" else None
        return wait("automático monitorando", ok, timeout=timeout, every=5)

    def precondition(self):
        assert self.group()["primaryServerName"] == "SQL-01", "o primário deveria ser o SQL-01"
        wait("réplica saudável", self.healthy, timeout=600, every=10)
        self.automatic(True)
        # Depois de um failover o intervalo mínimo (cooldown, 10 min aqui) segura o automático em Bloqueado.
        self.wait_monitoring(timeout=900)
        return {o["id"] for o in self.automatic_ops()}

    # AUTO-BLIP
    def blip(self):
        before = self.precondition()
        seconds = max(DETECTION // 3, 10)
        log(f"parando o sql01 por {seconds} s (menos que a detecção de {DETECTION} s)")
        docker("POST", f"/containers/{container('sql01')}/stop")
        states, end = set(), time.time() + seconds
        while time.time() < end:
            states.add(self.state()["state"])
            time.sleep(3)
        docker("POST", f"/containers/{container('sql01')}/start")
        end = time.time() + DETECTION + 120
        while time.time() < end:
            states.add(self.state()["state"])
            time.sleep(5)
        new = [o for o in self.automatic_ops() if o["id"] not in before]
        rw = wait("SQL-01 em READ_WRITE", lambda: sql("sql01", READ_ONLY) == "0", timeout=180, every=5)
        final = self.wait_monitoring()["state"]
        primary = self.group()["primaryServerName"]
        self.automatic(False)
        return {"estados_vistos": sorted(states), "failovers_disparados": len(new), "primario": primary, "estado_final": final,
                "sql01_read_write": bool(rw), "passed": not new and primary == "SQL-01"}

    def wait_automatic_failover(self, before, t0):
        def created():
            return next((o for o in self.automatic_ops() if o["id"] not in before), None)
        op = wait("failover automático disparar", created, timeout=DETECTION + 300, every=2)
        triggered_s = round(time.time() - t0)
        log(f"failover automático disparado {triggered_s} s após a falha: {op['fencingEvidence']}")

        def finished():
            o = self.admin("GET", f"/failovers/{op['id']}")
            if o["status"] == "Blocked":
                raise AssertionError(f"operação bloqueada: {[s for s in o['steps'] if s['status'] == 'Failed']}")
            return o if o["status"] == "Succeeded" else None
        o = wait("failover automático concluir", finished, timeout=900, every=3)
        done_s = round(time.time() - t0)
        wait("gravador escrevendo no SQL-02", self.writer_ok, timeout=180, every=3)
        writer_s = round(time.time() - t0)
        a = self.state()
        log(f"concluído em {done_s} s, gravador de volta em {writer_s} s, RPO {o['observedRpoSeconds']} s, automático {a['state']}")
        return o, {"disparo_s": triggered_s, "conclusao_s": done_s, "gravador_de_volta_s": writer_s, "rpo_s": o["observedRpoSeconds"],
                   "rto_s": o["observedRtoSeconds"], "aprovado_por": o["approvedBy"], "pedido_por": o["requestedBy"],
                   "volta_a_manual": not a["enabled"], "primario": self.group()["primaryServerName"]}

    # AUTO-LOSS
    def loss(self):
        before = self.precondition()
        self.sql01_name = sql("sql01", "SET NOCOUNT ON; SELECT @@SERVERNAME").split()[-1]
        log("parando agent01 e sql01 (perda do datacenter primário)")
        docker("POST", f"/containers/{container('agent01')}/stop")
        docker("POST", f"/containers/{container('sql01')}/stop")
        _, details = self.wait_automatic_failover(before, time.time())
        back = self.ct017()
        details["failback"] = {k: back[k] for k in ("linhas_perdidas", "perda_real_s", "sql01_read_only_ao_voltar", "primario_final")}
        details["passed"] = details["primario"] == "SQL-02" and details["volta_a_manual"] and back["primario_final"] == "SQL-01"
        return details

    # AUTO-NET
    def net(self):
        before = self.precondition()
        self.sql01_name = sql("sql01", "SET NOCOUNT ON; SELECT @@SERVERNAME").split()[-1]
        log(f"desligando sql01 e agent01 da rede {NETWORK} (continuam ligados e se enxergam na rede {ISLAND})")
        docker("POST", "/networks/create", {"Name": ISLAND, "CheckDuplicate": True})
        for svc in ("sql01", "agent01"):
            docker("POST", f"/networks/{ISLAND}/connect", {"Container": container(svc), "EndpointConfig": {"Aliases": [svc]}})
            docker("POST", f"/networks/{NETWORK}/disconnect", {"Container": container(svc), "Force": True})
        t0 = time.time()
        try:
            wait("SQL-01 se isolar sozinho (READ_ONLY)", lambda: sql("sql01", READ_ONLY) == "1", timeout=DETECTION + 300, every=3)
            fenced_s = round(time.time() - t0)
            log(f"SQL-01 em READ_ONLY {fenced_s} s após perder a rede")
            _, details = self.wait_automatic_failover(before, t0)
            details["auto_isolamento_s"] = fenced_s
        finally:
            log("religando sql01 e agent01 à rede")
            for svc in ("sql01", "agent01"):
                docker("POST", f"/networks/{NETWORK}/connect", {"Container": container(svc), "EndpointConfig": {"Aliases": [svc]}})
                docker("POST", f"/networks/{ISLAND}/disconnect", {"Container": container(svc), "Force": True})
            docker("DELETE", f"/networks/{ISLAND}")
        time.sleep(30)
        details["sql01_read_only_depois_da_rede"] = sql("sql01", READ_ONLY) == "1"
        back = self.ct017()
        details["failback"] = {k: back[k] for k in ("linhas_perdidas", "perda_real_s", "primario_final")}
        details["passed"] = (details["primario"] == "SQL-02" and details["volta_a_manual"] and details["sql01_read_only_depois_da_rede"]
                             and back["primario_final"] == "SQL-01")
        return details

    def run(self, only):
        plan = [("blip", "AUTO-BLIP", "Queda curta do primário: sem failover", self.blip),
                ("loss", "AUTO-LOSS", "Perda do datacenter primário: failover sozinho", self.loss),
                ("net", "AUTO-NET", "Primário isolado da rede: auto-isolamento e failover", self.net)]
        for key, sid, name, fn in plan:
            if not only or key in only:
                self.scenario(sid, name, fn)
                if not self.scenarios[-1]["passed"]:
                    break
        out = os.environ.get("LAB_REPORT_DIR") or ("/report" if os.path.isdir("/report") else ".")
        with open(os.path.join(out, "auto-failover-report.json"), "w", encoding="utf-8") as f:
            json.dump(self.scenarios, f, ensure_ascii=False, indent=2)
        print(json.dumps(self.scenarios, ensure_ascii=False, indent=2), flush=True)
        failed = [s["id"] for s in self.scenarios if not s["passed"]]
        if failed:
            raise SystemExit(f"reprovados: {failed}")
        log("failover automático aprovado no laboratório")


if __name__ == "__main__":
    AutoSuite().run(set(sys.argv[1:]))
