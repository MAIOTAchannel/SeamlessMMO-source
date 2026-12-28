#!/usr/bin/env bash
# i3 に gamelog のログ基盤を入れる: Loki、Loki の認証プロキシ、gamelog 専用 PostgreSQL、Fluent Bit。
#
# 実行: リポジトリの deploy/ フォルダを i3 にコピーし（例: ~/gamelog-apply/deploy）、
#   sudo bash ~/gamelog-apply/deploy/i3/gamelog/apply-i3.sh
# 何度実行してもよい（作成済みのボリューム・ネットワーク・データベースは作り直さない）。ZoneServer は再起動しない
# （seamless-zone@.service の更新は、各ゾーンの次の再起動から効く）。
#
# 秘密はこのスクリプトでは作らず、表示もしない。実行前に次のファイルを SECRETS_DIR（既定 /home/maiota/gamelog-apply）に置く。
#   gamelog-postgres.env       POSTGRES_PASSWORD=<値> の 1 行（gamelog 用 PostgreSQL のスーパーユーザー）
#   gamelog_writer.password    gamelog_writer のパスワードだけの 1 行（Pi の Secret gamelog-secrets と同じ値）
#   gamelog_reader.password    gamelog_reader のパスワードだけの 1 行（Pi の Secret gamelog-grafana-secrets と同じ値）
#   gamelog_cleaner.password   gamelog_cleaner のパスワードだけの 1 行（Pi の Secret gamelog-secrets と同じ値）
#   loki.htpasswd              Loki 認証プロキシ用の htpasswd（ユーザー名:ハッシュ。Pi の LOKI_BASIC_USER/PASSWORD に対応）
# パスワードに使える文字は英数字と . _ ~ + / = - だけ（psql の \set に安全に渡すため）。16 文字以上。
set -euo pipefail
umask 022

SECRETS_DIR="${SECRETS_DIR:-/home/maiota/gamelog-apply}"
DEPLOY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PG_CONTAINER=seamless-gamelog-postgres
PG_NETWORK=seamless-gamelog-pg
PG_SUBNET=10.203.54.0/24
PG_GATEWAY=10.203.54.1

[ "$(id -u)" -eq 0 ] || { echo "sudo で実行してください" >&2; exit 1; }

# 改行コードが CRLF でも LF にして置く（Windows のチェックアウトからコピーした場合に備える）。
install_text() { # mode src dst
  local tmp
  tmp="$(mktemp)"
  tr -d '\r' < "$2" > "$tmp"
  install -m "$1" "$tmp" "$3"
  rm -f "$tmp"
}
read_password() { # file -> stdout（中身は表示しない）
  local v
  v="$(tr -d '\r\n' < "$1")"
  if [[ ! "$v" =~ ^[A-Za-z0-9._~+/=-]{16,}$ ]]; then
    echo "$1: 16 文字以上で、英数字と . _ ~ + / = - だけにしてください" >&2
    exit 1
  fi
  printf '%s' "$v"
}
fixed_volume() { # image size mountpoint owner
  if ! mountpoint -q "$3"; then
    [ -f "$1" ] || { truncate -s "$2" "$1"; mkfs.ext4 -q "$1"; }
    mkdir -p "$3"
    grep -q "^$1 " /etc/fstab || echo "$1 $3 ext4 loop,nofail 0 2" >> /etc/fstab
    mount "$3"
  fi
  [ -z "$4" ] || chown "$4" "$3"
  df -h "$3" | tail -1
}

echo "[0/8] 入力の確認"
for f in i3/loki/loki-config.yaml i3/loki/nginx-loki-auth.conf i3/loki/seamless-loki.service \
         i3/loki/seamless-loki-proxy.service i3/fluent-bit/fluent-bit.conf i3/fluent-bit/parsers.conf \
         i3/fluent-bit/seamless-fluent-bit.service i3/gamelog/seamless-gamelog-postgres.service \
         i3/gamelog/gamelog-pg-hba.conf i3/seamless-zone@.service gamelog/init-gamelog.sql; do
  [ -f "$DEPLOY_DIR/$f" ] || { echo "見つからない: $DEPLOY_DIR/$f" >&2; exit 1; }
done
for f in gamelog-postgres.env gamelog_writer.password gamelog_reader.password gamelog_cleaner.password loki.htpasswd; do
  [ -s "$SECRETS_DIR/$f" ] || { echo "秘密のファイルが無い: $SECRETS_DIR/$f" >&2; exit 1; }
done
grep -Eq '^POSTGRES_PASSWORD=[A-Za-z0-9._~+/=-]{16,}$' <(tr -d '\r' < "$SECRETS_DIR/gamelog-postgres.env") \
  || { echo "gamelog-postgres.env は POSTGRES_PASSWORD=<16 文字以上> の形にしてください" >&2; exit 1; }
WRITER_PW="$(read_password "$SECRETS_DIR/gamelog_writer.password")"
READER_PW="$(read_password "$SECRETS_DIR/gamelog_reader.password")"
CLEANER_PW="$(read_password "$SECRETS_DIR/gamelog_cleaner.password")"

echo "[1/8] 固定サイズのボリューム（Loki 4G、gamelog の PostgreSQL 8G）"
fixed_volume /var/lib/seamless-loki.img 4G /var/lib/seamless-loki 10001:10001
# PostgreSQL のコンテナが PGDATA（サブフォルダ pgdata）の所有者を自分で直す。
fixed_volume /var/lib/seamless-gamelog-pg.img 8G /var/lib/seamless-gamelog-pg ""

echo "[2/8] journald の永続化と容量の上限（deploy/i3/README.md 4b）"
mkdir -p /var/log/journal /etc/systemd/journald.conf.d
systemd-tmpfiles --create --prefix /var/log/journal
cat > /etc/systemd/journald.conf.d/seamless.conf <<'CONF'
[Journal]
Storage=persistent
SystemMaxUse=2G
SystemKeepFree=6G
SystemMaxFileSize=128M
CONF
systemctl restart systemd-journald
journalctl --disk-usage

echo "[3/8] /etc/seamless に設定と秘密を置く"
install -d -m 755 /etc/seamless /var/lib/seamless-fluent-bit
install_text 644 "$DEPLOY_DIR/i3/loki/loki-config.yaml" /etc/seamless/loki-config.yaml
install_text 644 "$DEPLOY_DIR/i3/loki/nginx-loki-auth.conf" /etc/seamless/nginx-loki-auth.conf
install_text 644 "$DEPLOY_DIR/i3/fluent-bit/fluent-bit.conf" /etc/seamless/fluent-bit.conf
install_text 644 "$DEPLOY_DIR/i3/fluent-bit/parsers.conf" /etc/seamless/parsers.conf
install_text 644 "$DEPLOY_DIR/i3/gamelog/gamelog-pg-hba.conf" /etc/seamless/gamelog-pg-hba.conf
install_text 600 "$SECRETS_DIR/gamelog-postgres.env" /etc/seamless/gamelog-postgres.env
# nginx コンテナ（nginx ユーザー）が読むので、ハッシュだけのファイルは 644 にする。
install_text 644 "$SECRETS_DIR/loki.htpasswd" /etc/seamless/loki.htpasswd
( umask 077; printf 'GAMELOG_WRITER_PASSWORD=%s\n' "$WRITER_PW" > /etc/seamless/gamelog-fluent-bit.env )
chmod 600 /etc/seamless/gamelog-fluent-bit.env
echo 'LOKI_PROXY_BIND_IP=192.168.0.50' > /etc/seamless/loki-proxy.env
[ -f /etc/seamless/full-targets.json ] || echo '{"version":1,"targets":[]}' > /etc/seamless/full-targets.json
chmod 644 /etc/seamless/full-targets.json

echo "[4/8] docker ネットワーク $PG_NETWORK（$PG_SUBNET、ゲートウェイ $PG_GATEWAY は pg_hba で許可している）"
if ! docker network inspect "$PG_NETWORK" >/dev/null 2>&1; then
  docker network create --driver bridge --subnet "$PG_SUBNET" --gateway "$PG_GATEWAY" "$PG_NETWORK" >/dev/null
fi
# pg_hba はゲートウェイのアドレスで i3 自身からの接続を許可しているので、違っていたら止める。
# 10.203.54.0/24 は Docker の既定のアドレス帯（172.17-31.x、192.168.x）の外。作成に失敗したら、重なっている
# ネットワーク（ip route、docker network inspect）を確かめ、PG_SUBNET/PG_GATEWAY と pg_hba を一緒に変える。
actual_gw="$(docker network inspect -f '{{range .IPAM.Config}}{{.Gateway}}{{end}}' "$PG_NETWORK")"
[ "$actual_gw" = "$PG_GATEWAY" ] || { echo "$PG_NETWORK のゲートウェイが $actual_gw（期待 $PG_GATEWAY）" >&2; exit 1; }
docker network inspect -f '{{range .IPAM.Config}}{{.Subnet}} gw={{.Gateway}}{{end}}' "$PG_NETWORK"

echo "[5/8] systemd ユニット"
# 以前の構成（i3 → Pi の SSH トンネル）が入っていれば止めて外す。鍵と env ファイルは消さずに残す。
if [ -f /etc/systemd/system/seamless-gamelog-tunnel.service ]; then
  systemctl disable --now seamless-gamelog-tunnel.service || true
  rm -f /etc/systemd/system/seamless-gamelog-tunnel.service
  echo "  seamless-gamelog-tunnel.service を外した（/etc/seamless/gamelog-tunnel.* は残してある。不要なら手で消す）"
fi
install_text 644 "$DEPLOY_DIR/i3/loki/seamless-loki.service" /etc/systemd/system/seamless-loki.service
install_text 644 "$DEPLOY_DIR/i3/loki/seamless-loki-proxy.service" /etc/systemd/system/seamless-loki-proxy.service
install_text 644 "$DEPLOY_DIR/i3/gamelog/seamless-gamelog-postgres.service" /etc/systemd/system/seamless-gamelog-postgres.service
install_text 644 "$DEPLOY_DIR/i3/fluent-bit/seamless-fluent-bit.service" /etc/systemd/system/seamless-fluent-bit.service
# ZoneServer のユニットは journald の流量制限の指定だけが変わる。動いているゾーンは次の再起動から効く。
install_text 644 "$DEPLOY_DIR/i3/seamless-zone@.service" '/etc/systemd/system/seamless-zone@.service'
systemctl daemon-reload

echo "[6/8] gamelog の PostgreSQL を起動して初期化"
systemctl enable seamless-gamelog-postgres.service
systemctl restart seamless-gamelog-postgres.service
# 初回は initdb の後、ソケットだけの一時サーバーで初期化してから本番の設定で起動し直す。TCP（listen_addresses=*）で
# 受け付けを確かめれば、一時サーバーの間に先へ進まない（pg_isready は認証しないので pg_hba の拒否は関係ない）。
ready=0
for _ in $(seq 1 90); do
  if docker exec "$PG_CONTAINER" pg_isready -q -h 127.0.0.1 -p 5432 2>/dev/null; then ready=1; break; fi
  sleep 2
done
[ "$ready" -eq 1 ] || { echo "PostgreSQL が 3 分以内に受け付けを始めなかった（journalctl -u seamless-gamelog-postgres を確認）" >&2; exit 1; }
# パスワードは標準入力の \set で渡し、コマンドライン（ps で見える）には載せない。
{
  printf '\\set gamelog_writer_password %s\n' "$WRITER_PW"
  printf '\\set gamelog_reader_password %s\n' "$READER_PW"
  printf '\\set gamelog_cleaner_password %s\n' "$CLEANER_PW"
  tr -d '\r' < "$DEPLOY_DIR/gamelog/init-gamelog.sql"
} | docker exec -i -u postgres "$PG_CONTAINER" psql -q -X -v ON_ERROR_STOP=1 -d postgres >/dev/null
unset WRITER_PW READER_PW CLEANER_PW
echo "  init-gamelog.sql: ok"

echo "[7/8] Loki、認証プロキシ、Fluent Bit を起動"
systemctl enable --now seamless-loki.service
systemctl enable --now seamless-loki-proxy.service
systemctl enable seamless-fluent-bit.service
# pgsql 出力は起動時にだけ接続するので、PostgreSQL の準備ができた後で必ず起動し直す。
systemctl restart seamless-fluent-bit.service
sleep 15

echo "[8/8] 確認"
systemctl --no-pager --lines=0 status seamless-loki seamless-loki-proxy seamless-gamelog-postgres seamless-fluent-bit | grep -E '●|Active:' || true
curl -s -o /dev/null -w 'Loki ready (localhost): %{http_code}\n' http://127.0.0.1:3100/ready || true
curl -s -o /dev/null -w 'Proxy without auth (expect 401): %{http_code}\n' http://192.168.0.50:3101/ready || true
ss -ltn | grep -E ':3100 |:3101 |:15433 ' || true
docker exec -u postgres "$PG_CONTAINER" psql -X -At -d gamelog -c \
  "SELECT 'gamelog size: ' || pg_size_pretty(pg_database_size('gamelog')) || ', raw_events rows: ' || count(*) FROM ingest.raw_events;"
docker exec -u postgres "$PG_CONTAINER" psql -X -At -d postgres -c \
  "SELECT 'synchronous_commit=' || current_setting('synchronous_commit') || ', password_encryption=' || current_setting('password_encryption');"
echo "完了。Pi 側（Secret の POSTGRES_HOST=192.168.0.50 / POSTGRES_PORT=15433、Fluent Bit・CronJob・Grafana）の適用に進んでください。"
