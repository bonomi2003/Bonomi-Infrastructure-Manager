#!/bin/sh
# Instalador do agente do Bonomi Infrastructure Manager para Linux com systemd (SDD §29, D50–D52).
#
# Uso típico (o comando pronto aparece na tela Servidores depois do cadastro):
#   curl -fsSL https://bim.exemplo.com.br/agent/install.sh | sudo sh -s -- \
#     --bim https://bim.exemplo.com.br --grpc https://10.8.0.10:8443 --server-id <id> --token <token>
#
# Reexecutar atualiza o binário e mantém a configuração (/etc/bonomi-agent/agent.json) e a identidade
# (/var/lib/bonomi-agent). --dry-run mostra o que faria; --uninstall remove o serviço e o programa (mantém config e identidade).
set -eu

BIM="" ; SERVER_ID="" ; TOKEN="" ; GRPC="" ; SQL="" ; BACKUP_DIR="" ; INBOX_DIR="" ; PEER_PORT="" ; DOCKER_OPS=""
SHIPPING_ROOTS="" ; DATABASES="" ; PACKAGE="" ; SHA256="" ; ROOT="" ; NO_START=0 ; DRY_RUN=0 ; UNINSTALL=0

die() { echo "ERRO: $*" >&2; exit 1; }
say() { echo "==> $*"; }

while [ $# -gt 0 ]; do
  case "$1" in
    --bim) BIM="${2%/}"; shift 2 ;;
    --server-id) SERVER_ID="$2"; shift 2 ;;
    --token) TOKEN="$2"; shift 2 ;;
    --grpc) GRPC="$2"; shift 2 ;;
    --sql-connection) SQL="$2"; shift 2 ;;
    --backup-dir) BACKUP_DIR="$2"; shift 2 ;;
    --inbox-dir) INBOX_DIR="$2"; shift 2 ;;
    --shipping-root) SHIPPING_ROOTS="$SHIPPING_ROOTS
$2"; shift 2 ;;
    --database) DATABASES="$DATABASES
$2"; shift 2 ;;
    --peer-port) PEER_PORT="$2"; shift 2 ;;
    --docker-operations) DOCKER_OPS="true"; shift ;;
    --package) PACKAGE="$2"; shift 2 ;;
    --sha256) SHA256="$2"; shift 2 ;;
    --root) ROOT="${2%/}"; shift 2 ;;
    --no-start) NO_START=1; shift ;;
    --dry-run) DRY_RUN=1; shift ;;
    --uninstall) UNINSTALL=1; shift ;;
    -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
    *) die "opção desconhecida: $1" ;;
  esac
done

APP="$ROOT/opt/bonomi-agent"
CONFIG="$ROOT/etc/bonomi-agent/agent.json"
STATE="$ROOT/var/lib/bonomi-agent"
UNIT="$ROOT/etc/systemd/system/bonomi-agent.service"
USE_SYSTEMD=0
[ -z "$ROOT" ] && [ "$NO_START" -eq 0 ] && command -v systemctl >/dev/null 2>&1 && USE_SYSTEMD=1
[ -z "$ROOT" ] && [ "$DRY_RUN" -eq 0 ] && [ "$(id -u)" -ne 0 ] && die "rode como root (sudo)."

if [ "$UNINSTALL" -eq 1 ]; then
  say "Removendo o serviço e o programa (configuração e identidade ficam em $CONFIG e $STATE)"
  [ "$DRY_RUN" -eq 1 ] && exit 0
  if [ "$USE_SYSTEMD" -eq 1 ]; then systemctl disable --now bonomi-agent 2>/dev/null || true; fi
  rm -f "$UNIT"; rm -rf "$APP"
  [ "$USE_SYSTEMD" -eq 1 ] && systemctl daemon-reload
  say "Agente removido."
  exit 0
fi

case "$(uname -m)" in
  x86_64|amd64) RID="linux-x64" ;;
  aarch64|arm64) RID="linux-arm64" ;;
  *) die "arquitetura não suportada: $(uname -m)" ;;
esac
NAME="bonomi-agent-$RID.tar.gz"

if [ -z "$PACKAGE" ]; then
  [ -n "$BIM" ] || die "informe --bim (URL do painel do BIM) ou --package."
  command -v curl >/dev/null 2>&1 || die "instale o curl."
  LIST=$(curl -fsSL "$BIM/agent/packages") || die "não consegui ler $BIM/agent/packages."
  SHA256=$(printf '%s' "$LIST" | tr '{' '\n' | grep "\"file\": *\"$NAME\"" | sed -n 's/.*"sha256": *"\([0-9a-f]*\)".*/\1/p' | head -n 1)
  [ -n "$SHA256" ] || die "o BIM não tem o pacote $NAME."
fi
[ -n "$SHA256" ] || die "com --package, informe também --sha256."

say "Pacote $NAME (sha256 $SHA256)"
say "Programa em $APP, configuração em $CONFIG, identidade em $STATE"
[ "$USE_SYSTEMD" -eq 1 ] && say "Serviço systemd bonomi-agent (Type=notify, reinicia sozinho)"
if [ "$DRY_RUN" -eq 1 ]; then say "--dry-run: nada foi alterado."; exit 0; fi

TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT
if [ -z "$PACKAGE" ]; then
  curl -fsSL -o "$TMP/$NAME" "$BIM/agent/packages/$NAME?sha256=$SHA256" || die "falha ao baixar $NAME."
  PACKAGE="$TMP/$NAME"
fi
GOT=$(sha256sum "$PACKAGE" | cut -d' ' -f1)
[ "$GOT" = "$SHA256" ] || die "SHA-256 do pacote não confere (esperado $SHA256, veio $GOT). Nada foi instalado."

if [ "$USE_SYSTEMD" -eq 1 ] && systemctl is-active --quiet bonomi-agent; then
  say "Parando o agente para atualizar"
  systemctl stop bonomi-agent
fi
mkdir -p "$APP" "$(dirname "$CONFIG")" "$STATE" "$(dirname "$UNIT")"
chmod 700 "$STATE" "$(dirname "$CONFIG")"
tar -xzf "$PACKAGE" -C "$APP"
chmod 755 "$APP/Bonomi.BIM.Agent"

# Só as chaves informadas mudam; o resto do agent.json fica como estava (D51).
set -- --config "$CONFIG"
[ -n "$BIM" ] && set -- "$@" "Agent:ServerUrl=$BIM/"
[ -n "$SERVER_ID" ] && set -- "$@" "Agent:ServerId=$SERVER_ID"
[ -n "$TOKEN" ] && set -- "$@" "Agent:EnrollmentToken=$TOKEN"
[ -n "$GRPC" ] && set -- "$@" "Agent:GrpcUrl=$GRPC"
[ -n "$SQL" ] && set -- "$@" "Agent:SqlServer:ConnectionString=$SQL"
[ -n "$BACKUP_DIR" ] && set -- "$@" "Agent:SqlServer:BackupDirectory=$BACKUP_DIR"
[ -n "$INBOX_DIR" ] && set -- "$@" "Agent:SqlServer:InboxDirectory=$INBOX_DIR"
[ -n "$PEER_PORT" ] && set -- "$@" "Agent:Peer:Port=$PEER_PORT"
[ -n "$DOCKER_OPS" ] && set -- "$@" "Agent:Docker:AllowOperations=$DOCKER_OPS"
[ "$ROOT" != "" ] && set -- "$@" "Agent:StateDirectory=$STATE"
I=0
OLDIFS=$IFS; IFS='
'
for r in $SHIPPING_ROOTS; do
  [ -n "$r" ] || continue
  set -- "$@" "Agent:SqlServer:ShippingRoots:$I=$r"; I=$((I + 1))
done
I=0
for d in $DATABASES; do  # backup automático só dos bancos listados (SDD §30, D55)
  [ -n "$d" ] || continue
  set -- "$@" "Agent:SqlServer:Databases:$I=$d"; I=$((I + 1))
done
IFS=$OLDIFS
"$APP/Bonomi.BIM.Agent" configure "$@" >/dev/null || die "não consegui gravar $CONFIG."
chmod 600 "$CONFIG"

cat > "$UNIT" <<UNIT
[Unit]
Description=Bonomi Infrastructure Agent
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
ExecStart=/opt/bonomi-agent/Bonomi.BIM.Agent
WorkingDirectory=/opt/bonomi-agent
Environment=DOTNET_ENVIRONMENT=Production
Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/bonomi-agent/.net
Restart=always
RestartSec=5
NoNewPrivileges=true
ProtectSystem=full
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
UNIT

if [ "$USE_SYSTEMD" -eq 1 ]; then
  systemctl daemon-reload
  systemctl enable --now bonomi-agent >/dev/null
  systemctl restart bonomi-agent
  i=0
  while [ $i -lt 30 ]; do
    systemctl is-active --quiet bonomi-agent && break
    i=$((i + 1)); sleep 1
  done
  systemctl is-active --quiet bonomi-agent || die "o serviço não ficou ativo. Veja: journalctl -u bonomi-agent -n 50"
  say "Agente instalado e rodando. Ele aparece como Online na tela Servidores em alguns segundos."
else
  say "Agente instalado (serviço não iniciado)."
fi
