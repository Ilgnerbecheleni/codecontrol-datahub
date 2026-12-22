#!/bin/sh
# Instala o CodeControl DataHub como gateway Linux (serviço systemd), sem interface gráfica.
# Uso (como root), na pasta do pacote publicado para linux-x64 ou linux-arm64:
#   sudo ./install-gateway.sh [--config caminho/config.db]
# --config copia um banco de configurações preparado no Windows (dispositivos, variáveis, API REST).
# Uma instalação existente é atualizada: os dados em /var/lib/codecontrol-datahub são preservados
# e o config.db atual é copiado para backups/ antes de qualquer troca.
set -eu

APP_DIR=/opt/codecontrol-datahub
DATA_DIR=/var/lib/codecontrol-datahub
UNIT=/etc/systemd/system/codecontrol-datahub.service
HERE="$(cd "$(dirname "$0")" && pwd)"
PACKAGE="${PACKAGE:-$HERE/../..}"
CONFIG=""

while [ $# -gt 0 ]; do
  case "$1" in
    --config) CONFIG="$2"; shift 2 ;;
    --package) PACKAGE="$2"; shift 2 ;;
    *) echo "Opção desconhecida: $1" >&2; exit 2 ;;
  esac
done

if [ "$(id -u)" -ne 0 ]; then echo "Execute como root (sudo)." >&2; exit 1; fi
if [ ! -x "$PACKAGE/CodeControl.DataHub.Service" ]; then
  echo "CodeControl.DataHub.Service não encontrado em $PACKAGE (use --package <pasta publicada>)." >&2; exit 1
fi

id codecontrol >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin codecontrol
systemctl stop codecontrol-datahub 2>/dev/null || true

mkdir -p "$APP_DIR" "$DATA_DIR/config" "$DATA_DIR/backups"
if [ -f "$DATA_DIR/config/config.db" ]; then
  STAMP="$(date +%Y%m%d-%H%M%S)"
  mkdir -p "$DATA_DIR/backups/antes-da-atualizacao-$STAMP"
  cp -p "$DATA_DIR"/config/config.db* "$DATA_DIR/backups/antes-da-atualizacao-$STAMP/"
  echo "Cópia de segurança do cadastro: $DATA_DIR/backups/antes-da-atualizacao-$STAMP"
fi

cp -a "$PACKAGE"/. "$APP_DIR"/
chmod 755 "$APP_DIR/CodeControl.DataHub.Service"

if [ -n "$CONFIG" ]; then
  rm -f "$DATA_DIR/config/config.db-wal" "$DATA_DIR/config/config.db-shm"
  cp "$CONFIG" "$DATA_DIR/config/config.db"
  echo "Cadastro importado de $CONFIG"
fi

chown -R codecontrol:codecontrol "$DATA_DIR"
chmod 750 "$DATA_DIR"
cp "$HERE/codecontrol-datahub.service" "$UNIT"
systemctl daemon-reload
systemctl enable --now codecontrol-datahub
sleep 3
systemctl --no-pager --lines=5 status codecontrol-datahub || true
echo "Logs: journalctl -u codecontrol-datahub -f   ·   arquivos em $DATA_DIR/logs"
