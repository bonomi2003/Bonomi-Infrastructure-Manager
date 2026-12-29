#!/usr/bin/env python3
"""Falha se o PR muda o código do agente sem subir a <Version> dele (SDD §42, D93).

Uso, na raiz do repositório: python3 deploy/agent/check_version.py origin/main
"""
import re, subprocess, sys

CSPROJ = "src/Bonomi.BIM.Agent/Bonomi.BIM.Agent.csproj"
AGENT_PATHS = [
    "src/Bonomi.BIM.Agent/", "src/Bonomi.BIM.Agent.SqlServer/",
    "src/Bonomi.BIM.Contracts/Agents/", "src/Bonomi.BIM.Contracts/Protos/",
]


def git(*args):
    return subprocess.run(["git", *args], check=True, capture_output=True, text=True).stdout


def version(ref):
    m = re.search(r"<Version>(\d+)\.(\d+)\.(\d+)</Version>", git("show", f"{ref}:{CSPROJ}"))
    return tuple(map(int, m.groups())) if m else (1, 0, 0)  # sem <Version>, o .NET usa 1.0.0


def main(base):
    # Três pontos: só o que este PR mudou, sem contar o que entrou na base depois.
    if not git("diff", "--name-only", f"{base}...HEAD", "--", *AGENT_PATHS).strip():
        print("O agente não mudou; a versão continua a mesma.")
        return 0
    old, new = version(base), version("HEAD")
    text = lambda v: ".".join(map(str, v))
    if new > old:
        print(f"Versão do agente: {text(old)} -> {text(new)}")
        return 0
    print(f"O código do agente mudou, mas a versão não subiu ({text(old)} -> {text(new)}). Aumente a <Version> em {CSPROJ}.")
    return 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1]))
